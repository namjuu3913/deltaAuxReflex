"""Gaze tracker for QHD with independent validation and optional drift correction.

Install: pip install opencv-python mediapipe numpy
Put face_landmarker.task in the same directory.

Controls:
  ESC: exit
  R: recalibrate (start the 25-dot calibration again)
  V: repeat 9-dot accuracy validation
  C: show a center dot, collect ~1.2 seconds of gaze data and locally refine center

UDP: two float32 little-endian values (<ff), by default normalized [0, 1].
This reports *screen gaze*, not a mouse delta or game camera rotation.
"""

import math
import os
import socket
import struct
import sys
import time

if sys.platform == 'win32':
    try:
        import ctypes
        ctypes.windll.shcore.SetProcessDpiAwareness(2)
    except Exception:
        try:
            ctypes.windll.user32.SetProcessDPIAware()
        except Exception:
            pass

import cv2
import mediapipe as mp
import numpy as np
from mediapipe.tasks import python
from mediapipe.tasks.python import vision

SCREEN_WIDTH, SCREEN_HEIGHT = 2560, 1440
CAMERA_INDEX = 0
CAMERA_WIDTH, CAMERA_HEIGHT = 1280, 720  # Try 640x480 if webcam fps gets too low
UDP_IP, UDP_PORT = '127.0.0.1', 4242
OUTPUT_MODE = 'normalized'  # 'normalized' OR 'pixels'; never switch without matching receiver

CAL_GRID = 5  # 25 positions
SETTLE_SECONDS = 0.70
COLLECT_SECONDS = 0.90
MIN_SAMPLES = 12
SMOOTH_MIN_CUTOFF = 1.8  # Faster than prior setting; more responsive for games
SMOOTH_BETA = 0.35
DEADZONE_PX = 4.0
# Center-specific correction: fixes central bias without shifting corners.
CENTER_SETTLE_SECONDS = 0.65
CENTER_COLLECT_SECONDS = 1.20
CENTER_MIN_SAMPLES = 18
CENTER_RADIUS_PX = 340.0     # Local correction fades away from the calibrated center
CENTER_MAX_ERROR_PX = 230.0 # Larger errors suggest a bad calibration / head movement
WINDOW = 'Gaze QHD - Calibration and Accuracy Test'
MODEL_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'face_landmarker.task')


class OneEuroFilter:
    def __init__(self, mincutoff=1.8, beta=0.35, dcutoff=1.0):
        self.mincutoff = mincutoff
        self.beta = beta
        self.dcutoff = dcutoff
        self.xprev = None
        self.dxprev = 0.0
        self.tprev = None

    @staticmethod
    def alpha(cutoff, dt):
        return 1.0 / (1.0 + 1.0 / (2.0 * math.pi * cutoff * max(dt, 1e-4)))

    def update(self, val, t):
        if self.xprev is None:
            self.xprev, self.tprev = val, t
            return val
        dt = max(t - self.tprev, 1e-4)
        dx = (val - self.xprev) / dt
        ad = self.alpha(self.dcutoff, dt)
        dxhat = ad * dx + (1.0 - ad) * self.dxprev
        af = self.alpha(self.mincutoff + self.beta * abs(dxhat), dt)
        valhat = af * val + (1.0 - af) * self.xprev
        self.xprev, self.dxprev, self.tprev = valhat, dxhat, t
        return valhat


def point(lm, i, w, h):
    return np.array([lm[i].x * w, lm[i].y * h], dtype=np.float64)


def iris_features(lm, outer, inner, up, down, pupil_id, w, h):
    p0, p1 = point(lm, outer, w, h), point(lm, inner, w, h)
    if p0[0] > p1[0]:
        p0, p1 = p1, p0
    eye_axis = p1 - p0
    eye_width = float(np.linalg.norm(eye_axis))
    if eye_width < 4:
        return None
    eye_axis /= eye_width
    vertical_axis = np.array([-eye_axis[1], eye_axis[0]])
    openness = abs(np.dot(point(lm, down, w, h) - point(lm, up, w, h), vertical_axis)) / eye_width
    if openness < 0.08:  # Blink or heavily occluded iris
        return None
    offset = point(lm, pupil_id, w, h) - (p0 + p1) * 0.5
    return np.array([
        np.dot(offset, eye_axis) / eye_width,
        np.dot(offset, vertical_axis) / eye_width,
    ], dtype=np.float64)


def features(lm, w, h):
    if len(lm) < 478:
        raise ValueError('This face_landmarker.task does not expose iris landmarks 468 and 473.')
    l = iris_features(lm, 33, 133, 159, 145, 468, w, h)
    r = iris_features(lm, 362, 263, 386, 374, 473, w, h)
    if l is None or r is None:
        return None
    nose, lc, rc = point(lm, 1, w, h), point(lm, 234, w, h), point(lm, 454, w, h)
    top, chin = point(lm, 10, w, h), point(lm, 152, w, h)
    center = (lc + rc) * 0.5
    face_w = np.linalg.norm(rc - lc)
    face_h = np.linalg.norm(chin - top)
    if face_w < 20 or face_h < 20:
        return None
    yaw = (nose[0] - center[0]) / face_w
    pitch = (nose[1] - (top[1] + chin[1]) * 0.5) / face_h
    vec = np.array([
        l[0], l[1], r[0], r[1], yaw, pitch,
        center[0] / w, center[1] / h,
    ], dtype=np.float64)
    return vec if np.isfinite(vec).all() else None


class GazeModel:
    def fit(self, inputs, targets):
        inputs = np.asarray(inputs, dtype=np.float64)
        targets = np.asarray(targets, dtype=np.float64)
        self.mean = np.median(inputs, axis=0)
        floors = np.array([0.035, 0.025, 0.035, 0.025, 0.045, 0.045, 0.045, 0.045])
        self.scale = np.maximum(np.std(inputs, axis=0), floors)
        x = self.design(inputs)
        pen = np.eye(x.shape[1]); pen[0, 0] = 0
        # Select regularization using leave-one-point-out cross validation.
        best_score, best_strength = float('inf'), 1.0
        for strength in [0.1, 0.35, 1.0, 3.0, 10.0]:
            scores = []
            for i in range(len(x)):
                keep = np.arange(len(x)) != i
                coef = np.linalg.solve(x[keep].T @ x[keep] + strength * pen,
                                       x[keep].T @ targets[keep])
                error = (x[i] @ coef - targets[i]) * [SCREEN_WIDTH, SCREEN_HEIGHT]
                scores.append(float(np.linalg.norm(error)))
            score = float(np.median(scores))
            if score < best_score:
                best_score, best_strength = score, strength
        self.ridge = best_strength
        self.coef = np.linalg.solve(x.T @ x + best_strength * pen, x.T @ targets)
        return best_score

    def design(self, inputs):
        f = np.atleast_2d(inputs)
        z = np.clip((f - self.mean) / self.scale, -5.0, 5.0)
        ix = (z[:, 0] + z[:, 2]) * 0.5
        iy = (z[:, 1] + z[:, 3]) * 0.5
        return np.column_stack([np.ones(len(f)), z, ix * ix, iy * iy, ix * iy])

    def predict(self, features):
        return np.clip(self.design(features)[0] @ self.coef, 0.0, 1.0)


def local_center_correction(raw, center_anchor):
    """Anchor the *measured* central gaze at (0.5,0.5), fading correction at edges.

    center_anchor is the robust median model prediction measured while actually
    looking at the central target. Pixel-space radius avoids X/Y distortion on QHD.
    """
    if center_anchor is None:
        return raw
    delta_px = (raw - center_anchor) * np.array([SCREEN_WIDTH, SCREEN_HEIGHT])
    weight = math.exp(-0.5 * float(delta_px @ delta_px) / CENTER_RADIUS_PX**2)
    return np.clip(raw + (np.array([0.5, 0.5]) - center_anchor) * weight, 0.0, 1.0)


def accept_center_anchor(raw, source):
    """Return a validated center anchor, or None if calibration is unreliable."""
    raw = np.asarray(raw, dtype=np.float64)
    dxdy_px = (raw - 0.5) * [SCREEN_WIDTH, SCREEN_HEIGHT]
    magnitude = float(np.linalg.norm(dxdy_px))
    print(f'{source}: measured center error X={dxdy_px[0]:+.1f}px, '
          f'Y={dxdy_px[1]:+.1f}px, distance={magnitude:.1f}px')
    if magnitude > CENTER_MAX_ERROR_PX:
        print('Center error is too large for a local fix. Press R to recalibrate.')
        return None
    print('Center refinement accepted (applies near center; fades toward screen edges).')
    return raw.copy()


def grid_positions(size, lo=0.06, hi=0.94):
    vals = np.linspace(lo, hi, size)
    pts = []
    for row, y in enumerate(vals):
        sequence = vals if row % 2 == 0 else vals[::-1]
        pts.extend((float(x), float(y)) for x in sequence)
    return pts


def label(img, text, at, scale=0.8, color=(230, 230, 230)):
    (width, _), _ = cv2.getTextSize(text, cv2.FONT_HERSHEY_SIMPLEX, scale, 2)
    cv2.putText(img, text, ((img.shape[1] - width) // 2, at),
                cv2.FONT_HERSHEY_SIMPLEX, scale, color, 2, cv2.LINE_AA)


def full_screen_target(kind, target, count, total, elapsed, valid_count, pred=None):
    img = np.full((SCREEN_HEIGHT, SCREEN_WIDTH, 3), (21, 24, 30), dtype=np.uint8)
    tx = int(target[0] * (SCREEN_WIDTH - 1)); ty = int(target[1] * (SCREEN_HEIGHT - 1))
    cv2.circle(img, (tx, ty), 21, (230, 215, 65), -1, cv2.LINE_AA)
    cv2.circle(img, (tx, ty), 6, (255, 255, 255), -1, cv2.LINE_AA)
    settling = CENTER_SETTLE_SECONDS if kind == 'center_correction' else SETTLE_SECONDS
    collecting = CENTER_COLLECT_SECONDS if kind == 'center_correction' else COLLECT_SECONDS
    progress = np.clip((elapsed - settling) / collecting, 0, 1)
    cv2.ellipse(img, (tx, ty), (33, 33), -90, 0, int(progress * 360),
                (90, 210, 125), 4, cv2.LINE_AA)
    if pred is not None:
        px = int(pred[0] * (SCREEN_WIDTH - 1)); py = int(pred[1] * (SCREEN_HEIGHT - 1))
        cv2.circle(img, (px, py), 13, (90, 225, 100), 3, cv2.LINE_AA)
        cv2.line(img, (tx, ty), (px, py), (130, 160, 240), 2)
    title = {'calibration': 'CALIBRATION', 'validation': 'INDEPENDENT ACCURACY TEST',
             'center_correction': 'CENTER FINE TUNING'}[kind]
    label(img, f'{title}  {count}/{total}', int(SCREEN_HEIGHT * .15), 1.0)
    label(img, 'Look directly at the yellow dot; keep your head stable.', int(SCREEN_HEIGHT * .20))
    label(img, f'Captured: {valid_count} samples | ESC: exit', int(SCREEN_HEIGHT * .85), .7)
    cv2.imshow(WINDOW, img)


def tracking_window(pred, alive, stats, warning):
    img = np.full((400, 720, 3), (24, 27, 34), dtype=np.uint8)
    cv2.line(img, (360, 0), (360, 400), (80, 80, 80), 1)
    cv2.line(img, (0, 200), (720, 200), (80, 80, 80), 1)
    if pred is not None and alive:
        x = int(pred[0] * 719); y = int(pred[1] * 399)
        cv2.circle(img, (x, y), 10, (80, 215, 90), -1, cv2.LINE_AA)
        cv2.putText(img, f'Gaze ({pred[0]:.3f}, {pred[1]:.3f})', (16, 30),
                    cv2.FONT_HERSHEY_SIMPLEX, .7, (235, 235, 235), 2)
    else:
        cv2.putText(img, 'Iris / face not detected', (16, 30),
                    cv2.FONT_HERSHEY_SIMPLEX, .7, (80, 140, 250), 2)
    cv2.putText(img, stats, (16, 330), cv2.FONT_HERSHEY_SIMPLEX,
                .62, (235, 235, 235), 2, cv2.LINE_AA)
    if warning:
        cv2.putText(img, warning, (16, 356), cv2.FONT_HERSHEY_SIMPLEX,
                    .62, (80, 140, 250), 2, cv2.LINE_AA)
    cv2.putText(img, 'R: recalibrate   V: validate   C: center correction   ESC: quit',
                (12, 386), cv2.FONT_HERSHEY_SIMPLEX, .55, (200, 200, 200), 1)
    cv2.imshow(WINDOW, img)


def main():
    if not os.path.exists(MODEL_PATH):
        raise FileNotFoundError(f'Missing MediaPipe model: {MODEL_PATH}')
    if OUTPUT_MODE not in ('normalized', 'pixels'):
        raise ValueError('OUTPUT_MODE must be normalized or pixels')

    camera = cv2.VideoCapture(CAMERA_INDEX, cv2.CAP_DSHOW if sys.platform == 'win32' else cv2.CAP_ANY)
    if not camera.isOpened():
        camera.release()
        camera = cv2.VideoCapture(CAMERA_INDEX)
    if not camera.isOpened():
        raise RuntimeError('Webcam not available; check permissions or CAMERA_INDEX')
    camera.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*'MJPG'))
    camera.set(cv2.CAP_PROP_FRAME_WIDTH, CAMERA_WIDTH)
    camera.set(cv2.CAP_PROP_FRAME_HEIGHT, CAMERA_HEIGHT)
    camera.set(cv2.CAP_PROP_BUFFERSIZE, 1)
    print('Camera:', camera.get(cv2.CAP_PROP_FRAME_WIDTH), 'x',
          camera.get(cv2.CAP_PROP_FRAME_HEIGHT))
    print('25-dot calibration -> 9-dot independent validation -> UDP gaze tracking')
    print(f'UDP {UDP_IP}:{UDP_PORT} ({OUTPUT_MODE}, float32 x2)')

    opts = vision.FaceLandmarkerOptions(
        base_options=python.BaseOptions(model_asset_path=MODEL_PATH),
        running_mode=vision.RunningMode.VIDEO, num_faces=1,
        min_face_detection_confidence=.6, min_face_presence_confidence=.6,
        min_tracking_confidence=.6)

    cv2.namedWindow(WINDOW, cv2.WINDOW_NORMAL)
    cv2.setWindowProperty(WINDOW, cv2.WND_PROP_FULLSCREEN, cv2.WINDOW_FULLSCREEN)
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    calibration_points = grid_positions(CAL_GRID)
    validation_points = grid_positions(3, .16, .84)
    train_features, train_targets = [], []
    test_errors = []
    samples = []
    model = GazeModel()
    state = 'calibration'
    i = 0
    dot_started = time.perf_counter()
    started = dot_started
    last_ms = -1
    fx, fy = OneEuroFilter(SMOOTH_MIN_CUTOFF, SMOOTH_BETA), OneEuroFilter(SMOOTH_MIN_CUTOFF, SMOOTH_BETA)
    center_anchor = None
    last_sent = None
    stats = 'Not yet validated'
    reference_head = None
    validation_center_raw = None

    try:
        with vision.FaceLandmarker.create_from_options(opts) as detector:
            while True:
                ok, frame = camera.read()
                if not ok:
                    raise RuntimeError('Webcam stopped returning video frames')
                frame = cv2.flip(frame, 1)
                t = time.perf_counter()
                ms = max(int((t - started) * 1000), last_ms + 1)
                last_ms = ms
                rgb = cv2.cvtColor(frame, cv2.COLOR_BGR2RGB)
                result = detector.detect_for_video(mp.Image(image_format=mp.ImageFormat.SRGB, data=rgb), ms)
                f = features(result.face_landmarks[0], frame.shape[1], frame.shape[0]) if result.face_landmarks else None

                if state in ('calibration', 'validation', 'center_correction'):
                    dots = ([(.5, .5)] if state == 'center_correction' else
                            calibration_points if state == 'calibration' else validation_points)
                    duration = t - dot_started
                    settle = CENTER_SETTLE_SECONDS if state == 'center_correction' else SETTLE_SECONDS
                    collect = CENTER_COLLECT_SECONDS if state == 'center_correction' else COLLECT_SECONDS
                    required = CENTER_MIN_SAMPLES if state == 'center_correction' else MIN_SAMPLES
                    if f is not None and duration >= settle:
                        samples.append(f)
                    pred = model.predict(f) if state in ('validation', 'center_correction') and f is not None else None
                    full_screen_target(state, dots[i], i + 1, len(dots), duration, len(samples), pred)
                    if duration >= settle + collect and len(samples) >= required:
                        f_med = np.median(np.asarray(samples), axis=0)
                        if state == 'calibration':
                            train_features.append(f_med)
                            train_targets.append(dots[i])
                        elif state == 'validation':
                            p = model.predict(f_med)
                            if i == len(dots) // 2:  # 3x3 grid includes exact screen center
                                validation_center_raw = p.copy()
                            err = float(np.linalg.norm((p - dots[i]) * [SCREEN_WIDTH, SCREEN_HEIGHT]))
                            test_errors.append(err)
                            print(f'Validation dot {i+1:02}: error = {err:.0f}px')
                        else:  # C: robust multi-frame measurement of the actual center
                            center_anchor = accept_center_anchor(model.predict(f_med), 'Manual center refinement')
                        samples.clear()
                        i += 1
                        dot_started = t
                        if i == len(dots):
                            if state == 'calibration':
                                loocv = model.fit(train_features, train_targets)
                                print(f'Calibration complete. Leave-one-dot-out median: {loocv:.0f}px (estimate only)')
                                reference_head = np.median(np.asarray(train_features), axis=0)[6:8]
                                state = 'validation'
                                validation_center_raw = None
                                print('Independent validation now begins. Keep looking at each yellow dot.')
                            elif state == 'validation':
                                mean = float(np.mean(test_errors))
                                median = float(np.median(test_errors))
                                p90 = float(np.percentile(test_errors, 90))
                                stats = f'Validation median={median:.0f}px  mean={mean:.0f}px  P90={p90:.0f}px'
                                print(stats)
                                if median > 75:
                                    print('WARNING: Accuracy insufficient for small on-screen game targets.')
                                if validation_center_raw is not None:
                                    center_anchor = accept_center_anchor(validation_center_raw, 'Automatic validation center')
                                state = 'tracking'
                            else:
                                state = 'tracking'
                            if state == 'tracking':
                                cv2.setWindowProperty(WINDOW, cv2.WND_PROP_FULLSCREEN, cv2.WINDOW_NORMAL)
                                cv2.resizeWindow(WINDOW, 720, 400)
                                fx, fy = OneEuroFilter(SMOOTH_MIN_CUTOFF, SMOOTH_BETA), OneEuroFilter(SMOOTH_MIN_CUTOFF, SMOOTH_BETA)
                                last_sent = None
                            i = 0
                else:
                    p = None
                    warning = ''
                    if f is not None:
                        raw = local_center_correction(model.predict(f), center_anchor)
                        p = np.clip([fx.update(float(raw[0]), t), fy.update(float(raw[1]), t)], 0, 1)
                        if last_sent is not None:
                            err_px = np.linalg.norm((p - last_sent) * [SCREEN_WIDTH, SCREEN_HEIGHT])
                            if err_px < DEADZONE_PX:
                                p = last_sent.copy()
                        last_sent = p.copy()
                        if reference_head is not None and np.linalg.norm((f[6:8] - reference_head)) > 0.08:
                            warning = 'Head position changed: R to recalibrate'
                        elif center_anchor is not None:
                            dx, dy = (center_anchor - .5) * [SCREEN_WIDTH, SCREEN_HEIGHT]
                            warning = f'Center refined ({dx:+.0f}, {dy:+.0f}) px | C: redo'
                        out = p if OUTPUT_MODE == 'normalized' else p * [SCREEN_WIDTH - 1, SCREEN_HEIGHT - 1]
                        sock.sendto(struct.pack('<ff', float(out[0]), float(out[1])), (UDP_IP, UDP_PORT))
                    tracking_window(p, f is not None, stats, warning)

                key = cv2.waitKey(1) & 0xff
                if key == 27:
                    break
                if state == 'tracking' and key in (ord('r'), ord('R')):
                    print('Recalibration requested...')
                    state = 'calibration'
                    train_features.clear(); train_targets.clear(); test_errors.clear(); samples.clear()
                    i = 0; dot_started = t
                    center_anchor = None
                    validation_center_raw = None
                    cv2.setWindowProperty(WINDOW, cv2.WND_PROP_FULLSCREEN, cv2.WINDOW_FULLSCREEN)
                elif state == 'tracking' and key in (ord('v'), ord('V')):
                    print('Validation requested...')
                    state = 'validation'; i = 0; samples.clear(); test_errors.clear(); dot_started = t
                    cv2.setWindowProperty(WINDOW, cv2.WND_PROP_FULLSCREEN, cv2.WINDOW_FULLSCREEN)
                elif state == 'tracking' and key in (ord('c'), ord('C')):
                    print('Fine-tuning center: look at the yellow dot until it disappears.')
                    state = 'center_correction'
                    i = 0; samples.clear(); dot_started = t
                    cv2.setWindowProperty(WINDOW, cv2.WND_PROP_FULLSCREEN, cv2.WINDOW_FULLSCREEN)
                if cv2.getWindowProperty(WINDOW, cv2.WND_PROP_VISIBLE) < 1:
                    break
    finally:
        sock.close()
        camera.release()
        cv2.destroyAllWindows()


if __name__ == '__main__':
    main()
