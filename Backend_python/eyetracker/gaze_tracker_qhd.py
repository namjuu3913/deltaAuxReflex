"""16-point calibrated face + iris tracker for a 2560x1440 display.

Install: pip install opencv-python mediapipe numpy
Place face_landmarker.task beside this file.
"""

import os
import sys
import time
import math
import socket
import struct

# Make the OpenCV fullscreen window match physical pixels on Windows.
if sys.platform == "win32":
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

# ------------------------ Configuration ------------------------
SCREEN_WIDTH = 2560
SCREEN_HEIGHT = 1440
CAMERA_INDEX = 0
CAMERA_WIDTH = 640
CAMERA_HEIGHT = 480
UDP_IP = "127.0.0.1"
UDP_PORT = 4242

# "normalized" sends 0.0..1.0 (original UDP protocol).
# "pixels" sends 0..2559, 0..1439 (only for receivers expecting pixels).
OUTPUT_MODE = "normalized"

GRID_SIZE = 4                  # 4x4 = 16 calibration points; set 3 for 9 points
SETTLE_SECONDS = 0.65         # Time to move gaze to the next dot
COLLECT_SECONDS = 0.85        # Time to gather samples at each dot
MIN_SAMPLES = 10
SMOOTH_MIN_CUTOFF = 0.9
SMOOTH_BETA = 0.15
STILL_DEADZONE_PX = 3.0
RIDGE_STRENGTH = 0.35
WINDOW = "Gaze Calibration / Tracking"
MODEL_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "face_landmarker.task")
# ---------------------------------------------------------------


class OneEuroFilter:
    def __init__(self, mincutoff=0.9, beta=0.15, dcutoff=1.0):
        self.mincutoff = mincutoff
        self.beta = beta
        self.dcutoff = dcutoff
        self.x_prev = None
        self.dx_prev = 0.0
        self.t_prev = None

    @staticmethod
    def alpha(cutoff, dt):
        tau = 1.0 / (2.0 * math.pi * cutoff)
        return 1.0 / (1.0 + tau / max(dt, 1e-4))

    def filter(self, x, t):
        if self.x_prev is None:
            self.x_prev = x
            self.t_prev = t
            return x
        dt = max(t - self.t_prev, 1e-4)
        dx = (x - self.x_prev) / dt
        a_dx = self.alpha(self.dcutoff, dt)
        edx = a_dx * dx + (1 - a_dx) * self.dx_prev
        cutoff = self.mincutoff + self.beta * abs(edx)
        a = self.alpha(cutoff, dt)
        smoothed = a * x + (1 - a) * self.x_prev
        self.x_prev, self.dx_prev, self.t_prev = smoothed, edx, t
        return smoothed


def point(lm, i, w, h):
    return np.array([lm[i].x * w, lm[i].y * h], dtype=np.float64)


def eye_features(lm, outer, inner, upper, lower, iris, w, h):
    a = point(lm, outer, w, h)
    b = point(lm, inner, w, h)
    if a[0] > b[0]:
        a, b = b, a
    axis = b - a
    width = np.linalg.norm(axis)
    if width < 3.0:
        return None
    axis /= width
    down = np.array([-axis[1], axis[0]])
    center = (a + b) / 2.0
    pupil = point(lm, iris, w, h) - center
    openness = abs(np.dot(point(lm, lower, w, h) - point(lm, upper, w, h), down)) / width
    if openness < 0.085:  # Ignore blinks / closed eyes
        return None
    return np.array([np.dot(pupil, axis) / width, np.dot(pupil, down) / width])


def extract_features(lm, w, h):
    # The standard Face Landmarker model gives 478 landmarks, including irises.
    if len(lm) < 478:
        raise ValueError(
            f"Model returned {len(lm)} landmarks. A 478-landmark model with iris points is required."
        )
    left = eye_features(lm, 33, 133, 159, 145, 468, w, h)
    right = eye_features(lm, 362, 263, 386, 374, 473, w, h)
    if left is None or right is None:
        return None

    nose = point(lm, 1, w, h)
    cheek_l = point(lm, 234, w, h)
    cheek_r = point(lm, 454, w, h)
    forehead = point(lm, 10, w, h)
    chin = point(lm, 152, w, h)
    midpoint = (cheek_l + cheek_r) / 2.0
    face_w = np.linalg.norm(cheek_r - cheek_l)
    face_h = np.linalg.norm(chin - forehead)
    if face_w < 20 or face_h < 20:
        return None
    yaw = (nose[0] - midpoint[0]) / face_w
    pitch = (nose[1] - (forehead[1] + chin[1]) / 2.0) / face_h

    # Iris motion + head orientation + camera-relative head position.
    f = np.array([
        left[0], left[1], right[0], right[1],
        yaw, pitch, midpoint[0] / w, midpoint[1] / h,
    ], dtype=np.float64)
    return f if np.isfinite(f).all() else None


class CalibratedRegressor:
    def fit(self, features, targets):
        features = np.asarray(features, dtype=np.float64)
        targets = np.asarray(targets, dtype=np.float64)
        self.mean = np.median(features, axis=0)
        # Floors keep nearly constant head/position features from amplifying noise.
        floor = np.array([0.035, 0.025, 0.035, 0.025, 0.045, 0.045, 0.045, 0.045])
        self.scale = np.maximum(np.std(features, axis=0), floor)
        design = self.design(features)
        penalty = np.eye(design.shape[1]) * RIDGE_STRENGTH
        penalty[0, 0] = 0.0  # Don't regularize the intercept
        self.coefficients = np.linalg.solve(
            design.T @ design + penalty, design.T @ targets
        )
        fitted = np.clip(design @ self.coefficients, 0, 1)
        px = (fitted - targets) * np.array([SCREEN_WIDTH, SCREEN_HEIGHT])
        return np.mean(np.linalg.norm(px, axis=1))

    def design(self, features):
        a = np.atleast_2d(features)
        z = np.clip((a - self.mean) / self.scale, -5, 5)
        # Low-order nonlinearity helps handle gaze near the screen edges.
        eye_x = (z[:, 0] + z[:, 2]) / 2
        eye_y = (z[:, 1] + z[:, 3]) / 2
        return np.column_stack([
            np.ones(len(z)), z,
            eye_x * eye_x, eye_y * eye_y, eye_x * eye_y,
        ])

    def predict(self, features):
        p = self.design(features)[0] @ self.coefficients
        return np.clip(p, 0.0, 1.0)


def calibration_points(grid):
    positions = np.linspace(0.06, 0.94, grid)
    result = []
    for row, y in enumerate(positions):
        xs = positions if row % 2 == 0 else positions[::-1]
        for x in xs:
            result.append((float(x), float(y)))
    return result


def put_centered(img, text, y, scale=1.0, color=(220, 220, 220)):
    font = cv2.FONT_HERSHEY_SIMPLEX
    thickness = 2
    (w, _), _ = cv2.getTextSize(text, font, scale, thickness)
    cv2.putText(img, text, ((img.shape[1] - w) // 2, y),
                font, scale, color, thickness, cv2.LINE_AA)


def show_calibration(target, index, count, elapsed, feature_ok, valid_samples):
    img = np.zeros((SCREEN_HEIGHT, SCREEN_WIDTH, 3), dtype=np.uint8)
    img[:] = (20, 23, 29)
    x = int(target[0] * (SCREEN_WIDTH - 1))
    y = int(target[1] * (SCREEN_HEIGHT - 1))
    cv2.circle(img, (x, y), 18, (250, 220, 75), -1, cv2.LINE_AA)
    cv2.circle(img, (x, y), 6, (255, 255, 255), -1, cv2.LINE_AA)
    progress = np.clip((elapsed - SETTLE_SECONDS) / COLLECT_SECONDS, 0, 1)
    cv2.ellipse(img, (x, y), (32, 32), -90, 0, int(progress * 360),
                (100, 220, 100), 4, cv2.LINE_AA)
    put_centered(img, f"LOOK AT THE DOT   {index + 1} / {count}", int(SCREEN_HEIGHT * 0.17), 1.15)
    message = "Face and iris detected" if feature_ok else "Please face the camera / open eyes"
    put_centered(img, message, int(SCREEN_HEIGHT * 0.21), 0.75, (110, 220, 110) if feature_ok else (80, 130, 255))
    put_centered(img, f"Samples: {valid_samples}    |    ESC: quit", int(SCREEN_HEIGHT * 0.80), 0.7)
    cv2.imshow(WINDOW, img)


def show_tracking(p, feature_ok):
    # After calibration, this small window can be minimized while UDP runs.
    img = np.full((360, 640, 3), (25, 29, 34), dtype=np.uint8)
    cv2.line(img, (320, 0), (320, 360), (65, 65, 65), 1)
    cv2.line(img, (0, 180), (640, 180), (65, 65, 65), 1)
    if p is not None and feature_ok:
        cv2.circle(img, (int(p[0] * 639), int(p[1] * 359)), 9, (80, 240, 100), -1, cv2.LINE_AA)
        label = f"x={p[0]:.3f}  y={p[1]:.3f}"
    else:
        label = "Face / iris not detected"
    cv2.putText(img, label, (17, 32), cv2.FONT_HERSHEY_SIMPLEX,
                0.7, (230, 230, 230), 2, cv2.LINE_AA)
    cv2.putText(img, "R: recalibrate   ESC: quit", (17, 340),
                cv2.FONT_HERSHEY_SIMPLEX, 0.6, (180, 180, 180), 1, cv2.LINE_AA)
    cv2.imshow(WINDOW, img)


def main():
    if OUTPUT_MODE not in ("normalized", "pixels"):
        raise ValueError("OUTPUT_MODE must be 'normalized' or 'pixels'")
    if not os.path.isfile(MODEL_PATH):
        raise FileNotFoundError(f"Model not found: {MODEL_PATH}")

    camera = cv2.VideoCapture(CAMERA_INDEX, cv2.CAP_DSHOW if sys.platform == "win32" else cv2.CAP_ANY)
    if not camera.isOpened():
        camera.release()
        camera = cv2.VideoCapture(CAMERA_INDEX)
    if not camera.isOpened():
        raise RuntimeError("Could not open webcam. Try CAMERA_INDEX = 1 or check camera permissions.")
    camera.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*"MJPG"))
    camera.set(cv2.CAP_PROP_FRAME_WIDTH, CAMERA_WIDTH)
    camera.set(cv2.CAP_PROP_FRAME_HEIGHT, CAMERA_HEIGHT)
    camera.set(cv2.CAP_PROP_BUFFERSIZE, 1)

    socket_udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    options = vision.FaceLandmarkerOptions(
        base_options=python.BaseOptions(model_asset_path=MODEL_PATH),
        running_mode=vision.RunningMode.VIDEO,
        num_faces=1,
        min_face_detection_confidence=0.6,
        min_face_presence_confidence=0.6,
        min_tracking_confidence=0.6,
    )
    points = calibration_points(GRID_SIZE)
    captured_features = []
    captured_targets = []
    samples = []
    index = 0
    mode = "calibration"
    dot_started = time.perf_counter()
    run_started = dot_started
    last_timestamp_ms = -1
    last_sent = None
    fx = OneEuroFilter(SMOOTH_MIN_CUTOFF, SMOOTH_BETA)
    fy = OneEuroFilter(SMOOTH_MIN_CUTOFF, SMOOTH_BETA)
    model = CalibratedRegressor()

    cv2.namedWindow(WINDOW, cv2.WINDOW_NORMAL)
    cv2.setWindowProperty(WINDOW, cv2.WND_PROP_FULLSCREEN, cv2.WINDOW_FULLSCREEN)
    print(f"Calibration: {GRID_SIZE * GRID_SIZE} dots, {SCREEN_WIDTH}x{SCREEN_HEIGHT}")
    print(f"UDP: {UDP_IP}:{UDP_PORT} (output: {OUTPUT_MODE})")
    print("Keep your head in a comfortable, relatively stable position; move your EYES to each dot.")

    try:
        with vision.FaceLandmarker.create_from_options(options) as detector:
            while True:
                ok, frame = camera.read()
                if not ok or frame is None:
                    raise RuntimeError("Camera stopped returning frames.")
                frame = cv2.flip(frame, 1)
                rgb = cv2.cvtColor(frame, cv2.COLOR_BGR2RGB)
                frame_time = time.perf_counter()
                timestamp_ms = max(int((frame_time - run_started) * 1000), last_timestamp_ms + 1)
                last_timestamp_ms = timestamp_ms
                result = detector.detect_for_video(
                    mp.Image(image_format=mp.ImageFormat.SRGB, data=rgb), timestamp_ms
                )
                feature = None
                if result.face_landmarks:
                    feature = extract_features(result.face_landmarks[0], frame.shape[1], frame.shape[0])

                if mode == "calibration":
                    elapsed = frame_time - dot_started
                    if feature is not None and elapsed >= SETTLE_SECONDS:
                        samples.append(feature)

                    show_calibration(points[index], index, len(points), elapsed,
                                     feature is not None, len(samples))
                    if elapsed >= SETTLE_SECONDS + COLLECT_SECONDS and len(samples) >= MIN_SAMPLES:
                        # Median of multiple frames suppresses blink and tracking outliers.
                        captured_features.append(np.median(samples, axis=0))
                        captured_targets.append(points[index])
                        index += 1
                        samples.clear()
                        dot_started = frame_time
                        if index == len(points):
                            error_px = model.fit(captured_features, captured_targets)
                            print(f"Calibration complete. Training-point mean error: {error_px:.0f} px (not a real-world accuracy guarantee)")
                            mode = "tracking"
                            cv2.setWindowProperty(WINDOW, cv2.WND_PROP_FULLSCREEN, cv2.WINDOW_NORMAL)
                            cv2.resizeWindow(WINDOW, 640, 360)
                            fx = OneEuroFilter(SMOOTH_MIN_CUTOFF, SMOOTH_BETA)
                            fy = OneEuroFilter(SMOOTH_MIN_CUTOFF, SMOOTH_BETA)
                            last_sent = None
                else:
                    shown = None
                    if feature is not None:
                        predicted = model.predict(feature)
                        # Filter in normalized space; compare deadzone in physical pixels.
                        px = np.array([
                            fx.filter(float(predicted[0]), frame_time),
                            fy.filter(float(predicted[1]), frame_time),
                        ])
                        px = np.clip(px, 0.0, 1.0)
                        if last_sent is not None:
                            delta = (px - last_sent) * np.array([SCREEN_WIDTH, SCREEN_HEIGHT])
                            if np.linalg.norm(delta) < STILL_DEADZONE_PX:
                                px = last_sent.copy()
                        last_sent = px.copy()
                        shown = px
                        if OUTPUT_MODE == "pixels":
                            payload = px * np.array([SCREEN_WIDTH - 1, SCREEN_HEIGHT - 1])
                        else:
                            payload = px
                        socket_udp.sendto(struct.pack("<ff", float(payload[0]), float(payload[1])),
                                          (UDP_IP, UDP_PORT))
                    show_tracking(shown, feature is not None)

                key = cv2.waitKey(1) & 0xFF
                if key == 27:  # ESC
                    break
                if key in (ord("r"), ord("R")) and mode == "tracking":
                    print("Recalibrating...")
                    mode = "calibration"
                    captured_features.clear()
                    captured_targets.clear()
                    samples.clear()
                    index = 0
                    dot_started = time.perf_counter()
                    cv2.setWindowProperty(WINDOW, cv2.WND_PROP_FULLSCREEN, cv2.WINDOW_FULLSCREEN)
                if cv2.getWindowProperty(WINDOW, cv2.WND_PROP_VISIBLE) < 1:
                    break
    finally:
        camera.release()
        socket_udp.close()
        cv2.destroyAllWindows()


if __name__ == "__main__":
    main()
