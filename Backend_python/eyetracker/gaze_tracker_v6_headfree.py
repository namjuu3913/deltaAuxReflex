"""QHD gaze tracker V6 (head-motion compensated): MediaPipe iris + blendshapes + 3D head pose.

Goal: aim with the eyes while head motion (breathing, micro sway, deliberate head turns) does not shake the cursor.

Why head motion became noise in V5, and how V6 handles it
  1) Head angle/position were regression inputs, but the head was nearly still during calibration → the head coefficients fit noise
     and small head movements moved the cursor erratically.
     → Added a head calibration stage: also learn from data where you keep looking at one point while slowly moving the head.
        Learning "the target stays the same while the head/eyes change" directly makes head motion cancel out.
  2) The CNN re-estimated head pose from each frame's crop → jitter.
     → Use the MediaPipe facial transformation matrix (a 3D rigid pose fitted to the whole face mesh): far more stable.
  3) Eye signals were camera-relative, so head rotation leaked in.
     → Two head-relative eye signals: iris position relative to the eye-corner axis (roll corrected) + eyeLook* blendshapes (eye rotation independent of the head).
  4) During fast head turns, motion blur shakes the landmarks → apply stronger output smoothing only then.

Install: pip install opencv-python mediapipe numpy      (no OpenVINO needed)
Put face_landmarker.task next to this file.

Controls (tracking window)
  ESC: quit   R: recalibrate   V: 9-point accuracy check   H: head sway check   D: debug (show raw values before correction)

UDP: float32 x2 little-endian ('<ff'), screen coordinates normalized 0–1 by default → 127.0.0.1:4242 (game gaze reticle).
"""

import math
import os
import socket
import struct
import sys
import time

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

# ------------------------------ Settings ------------------------------
SCREEN_WIDTH, SCREEN_HEIGHT = 2560, 1440
CAMERA_INDEX = 0
# camera mode: "1080p60" (lowest latency, recommended) or "4k30" (4x iris pixels, 33 ms frame interval)
CAMERA_MODE = "1080p60"
CAMERA_MODES = {"1080p60": (1920, 1080, 60), "4k30": (3840, 2160, 30), "720p60": (1280, 720, 60)}
# downscaled to this width for MediaPipe (the model crops the face to a small size internally, so 4K input only costs CPU)
DETECT_WIDTH = 1280
# precise iris-center refinement in the full-resolution eye region (experimental): "auto" = only when source width >= 2560 (4K), or force True/False
# measured (this camera): enabling it actually increases frame-to-frame iris jitter (1080p x 10.6→12.1, y 4.7→7.2 / 4K y 4.2→7.4)
# → off by default. MediaPipe iris landmarks are more stable.
IRIS_REFINE = False
UDP_IP, UDP_PORT = "127.0.0.1", 4242
OUTPUT_MODE = "normalized"            # "normalized" (0–1) or "pixels"

GRID_SIZE = 4                         # 4x4 = 16 points (head still, eyes only)
SETTLE_SECONDS = 0.7
COLLECT_SECONDS = 0.9
MIN_SAMPLES = 12

# head calibration stage: look at these points while slowly moving the head (left-right → up-down → circle)
HEAD_TARGETS = [(0.5, 0.5), (0.22, 0.5), (0.78, 0.5), (0.5, 0.22), (0.5, 0.78)]
HEAD_SECONDS = 6.0                    # head-motion time per point (left-right → up-down → circle → forward-back, 1.5 s each)
HEAD_SETTLE = 0.8
HEAD_WEIGHT = 1.0                     # total weight of the head stage (relative to all grid points)

# output filter (normalized coordinate units). Strong at MIN_CUTOFF while fixating, fast via BETA during saccades.
SMOOTH_MIN_CUTOFF = 1.2
SMOOTH_BETA = 0.35
# extra smoothing during fast head turns (°/s): cutoff /= 1 + head_speed / HEAD_SPEED_REF
HEAD_SPEED_REF = 60.0

BLINK_OPENNESS = 0.085                # eye openness below this = blink → hold the previous output
WINDOW = "Gaze V6 (head compensated)"
MODEL_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "face_landmarker.task")
# ------------------------------------------------------------------

# feature vector indices
EYE = slice(0, 4)     # iris_x, iris_y, bs_x, bs_y   (head-relative eye rotation)
HEAD = slice(4, 10)   # yaw, pitch, roll (deg), pos_x, pos_y (angular position relative to camera), dist (cm)
N_FEAT = 10
# standardization floor: keeps noise in nearly constant features from being amplified
SCALE_FLOOR = np.array([0.03, 0.03, 0.05, 0.05, 2.0, 2.0, 2.0, 0.02, 0.02, 1.5])


class OneEuroFilter:
    def __init__(self, mincutoff=1.0, beta=0.3, dcutoff=1.0):
        self.mincutoff, self.beta, self.dcutoff = mincutoff, beta, dcutoff
        self.x_prev = None
        self.dx_prev = 0.0
        self.t_prev = None

    @staticmethod
    def alpha(cutoff, dt):
        return 1.0 / (1.0 + 1.0 / (2.0 * math.pi * cutoff * max(dt, 1e-4)))

    def update(self, x, t, cutoff_scale=1.0):
        if self.x_prev is None:
            self.x_prev, self.t_prev = x, t
            return x
        dt = max(t - self.t_prev, 1e-4)
        dx = (x - self.x_prev) / dt
        ad = self.alpha(self.dcutoff, dt)
        edx = ad * dx + (1 - ad) * self.dx_prev
        cutoff = (self.mincutoff + self.beta * abs(edx)) * cutoff_scale
        a = self.alpha(cutoff, dt)
        x_hat = a * x + (1 - a) * self.x_prev
        self.x_prev, self.dx_prev, self.t_prev = x_hat, edx, t
        return x_hat


# ------------------------------ Feature extraction ------------------------------
def _pt(lm, i, w, h):
    return np.array([lm[i].x * w, lm[i].y * h], dtype=np.float64)


def _eye(lm, outer, inner, upper, lower, iris, w, h, iris_xy=None):
    """Iris position relative to the eye-corner axis (roll independent). Returns (x, y, eye width, openness) or None
    iris_xy: refined iris center (normalized coordinates). None = use the MediaPipe value"""
    a, b = _pt(lm, outer, w, h), _pt(lm, inner, w, h)
    if a[0] > b[0]:
        a, b = b, a
    axis = b - a
    width = float(np.linalg.norm(axis))
    if width < 6.0:
        return None
    axis /= width
    down = np.array([-axis[1], axis[0]])
    center = (a + b) * 0.5
    ipt = np.array([iris_xy[0] * w, iris_xy[1] * h]) if iris_xy is not None else _pt(lm, iris, w, h)
    rel = ipt - center
    openness = abs(float(np.dot(_pt(lm, lower, w, h) - _pt(lm, upper, w, h), down))) / width
    return float(np.dot(rel, axis)) / width, float(np.dot(rel, down)) / width, width, openness


def head_pose(matrix):
    """MediaPipe facial transformation matrix(4x4) → yaw, pitch, roll(deg), pos_x, pos_y, dist(cm)"""
    m = np.asarray(matrix, dtype=np.float64).reshape(4, 4)
    r, t = m[:3, :3], m[:3, 3]
    fwd = r @ np.array([0.0, 0.0, 1.0])          # face forward direction
    yaw = math.degrees(math.atan2(fwd[0], fwd[2]))
    pitch = math.degrees(math.atan2(-fwd[1], math.hypot(fwd[0], fwd[2])))
    roll = math.degrees(math.atan2(r[1, 0], r[0, 0]))
    dist = max(abs(t[2]), 1e-3)
    return yaw, pitch, roll, t[0] / dist, t[1] / dist, dist


def blend_gaze(blendshapes):
    """eyeLook* blendshapes → head-relative eye rotation (x: subject's left/right, y: up/down)"""
    s = {c.category_name: c.score for c in blendshapes}
    bx = ((s.get("eyeLookOutLeft", 0) - s.get("eyeLookInLeft", 0))
          + (s.get("eyeLookInRight", 0) - s.get("eyeLookOutRight", 0))) * 0.5
    by = ((s.get("eyeLookUpLeft", 0) - s.get("eyeLookDownLeft", 0))
          + (s.get("eyeLookUpRight", 0) - s.get("eyeLookDownRight", 0))) * 0.5
    return bx, by


def refine_iris(full, lm, c_idx, e_idx):
    """Recompute the iris center in the eye region of the original (unmirrored) high-res frame → normalized (x, y) in mirrored coordinates

    Takes the weighted centroid of dark pixels inside the MediaPipe iris circle (center + 4 rim points).
    To resist eyelids/reflections: inside the circle only, darkest 35% only, shift limited to 35% of the radius.
    Returns None on insufficient resolution or failure (→ use the MediaPipe value).
    """
    H, W = full.shape[:2]
    # landmarks are in mirrored image space → original x = (1 - x) * W
    cx, cy = (1.0 - lm[c_idx].x) * W, lm[c_idx].y * H
    edges = np.array([[(1.0 - lm[i].x) * W, lm[i].y * H] for i in e_idx])
    r = float(np.mean(np.linalg.norm(edges - [cx, cy], axis=1)))
    if not np.isfinite(r) or r < 6.0:
        return None
    half = int(r * 1.3) + 2
    x0, y0 = int(cx) - half, int(cy) - half
    if x0 < 0 or y0 < 0 or x0 + 2 * half >= W or y0 + 2 * half >= H:
        return None
    crop = cv2.cvtColor(full[y0:y0 + 2 * half, x0:x0 + 2 * half], cv2.COLOR_BGR2GRAY).astype(np.float32)
    yy, xx = np.mgrid[0:2 * half, 0:2 * half]
    lx, ly = cx - x0, cy - y0
    inside = (xx - lx) ** 2 + (yy - ly) ** 2 <= (0.9 * r) ** 2
    vals = crop[inside]
    if vals.size < 30:
        return None
    thr = np.percentile(vals, 35)
    wgt = np.clip(thr - crop, 0, None) * inside
    total = float(wgt.sum())
    if total < 1e-3:
        return None
    mx, my = float((wgt * xx).sum() / total), float((wgt * yy).sum() / total)
    d = np.array([mx - lx, my - ly])
    n = float(np.linalg.norm(d))
    if n > 0.35 * r:
        d *= 0.35 * r / n
    rx, ry = cx + d[0], cy + d[1]
    return 1.0 - rx / W, ry / H


def extract(result, w, h, full=None):
    """→ (feature vector, status string). (None, reason) if no face / blinking
    full: original high-res frame (before mirroring). If given, the iris center is refined"""
    if not result.face_landmarks:
        return None, "Face not detected"
    lm = result.face_landmarks[0]
    if len(lm) < 478:
        return None, "Iris landmarks missing (need 478-landmark model)"
    li = ri = None
    if full is not None:
        li = refine_iris(full, lm, 468, (469, 470, 471, 472))
        ri = refine_iris(full, lm, 473, (474, 475, 476, 477))
    left = _eye(lm, 33, 133, 159, 145, 468, w, h, li)
    right = _eye(lm, 362, 263, 386, 374, 473, w, h, ri)
    if left is None or right is None:
        return None, "Eyes not visible"
    if min(left[3], right[3]) < BLINK_OPENNESS:
        return None, "Blink"
    # turning the head shrinks the far eye and increases its noise → weighted mean by eye width
    wl, wr = left[2], right[2]
    ix = (left[0] * wl + right[0] * wr) / (wl + wr)
    iy = (left[1] * wl + right[1] * wr) / (wl + wr)
    bx, by = blend_gaze(result.face_blendshapes[0]) if result.face_blendshapes else (0.0, 0.0)
    if not result.facial_transformation_matrixes:
        return None, "Head pose unavailable"
    pose = head_pose(result.facial_transformation_matrixes[0])
    f = np.array([ix, iy, bx, by, *pose], dtype=np.float64)
    return (f, "") if np.isfinite(f).all() else (None, "Invalid features")


# ------------------------------ Regression model ------------------------------
class GazeModel:
    """Weighted ridge regression: screen coordinate = W · [1, standardized features, eye quadratic terms, distance interaction terms]

    Distance interaction terms: on-screen position ≈ distance × tan(gaze angle), so distance changes act multiplicatively, not additively.
    (moving closer, the same gaze angle covers a shorter on-screen distance; moving away, a longer one)
    → add terms multiplying the gaze-angle signals (eye rotation x/y, head yaw/pitch) by the relative distance change (dist/ref - 1).
    """
    LEAN_UNIT = 0.10   # 10% distance change = 1 (similar scale to the other standardized features so the ridge treats them fairly)

    def design(self, feats):
        f = np.atleast_2d(feats)
        z = np.clip((f - self.mean) / self.scale, -6, 6)
        ex = (z[:, 0] + z[:, 2]) * 0.5
        ey = (z[:, 1] + z[:, 3]) * 0.5
        lean = np.clip((f[:, 9] / self.dist_ref - 1.0) / self.LEAN_UNIT, -4, 4)
        return np.column_stack([np.ones(len(z)), z, ex * ex, ey * ey, ex * ey,
                                ex * lean, ey * lean, z[:, 4] * lean, z[:, 5] * lean])

    def _solve(self, x, y, w, strength):
        pen = np.eye(x.shape[1]) * strength
        pen[0, 0] = 0.0
        xw = x * w[:, None]
        return np.linalg.solve(x.T @ xw + pen, xw.T @ y)

    def fit(self, grid_feats, grid_targets, head_feats, head_targets):
        gf, gt = np.asarray(grid_feats), np.asarray(grid_targets)
        hf = np.asarray(head_feats).reshape(-1, N_FEAT)
        ht = np.asarray(head_targets).reshape(-1, 2)
        allf = np.vstack([gf, hf]) if len(hf) else gf
        self.mean = np.median(allf, axis=0)
        self.scale = np.maximum(np.std(allf, axis=0), SCALE_FLOOR)
        self.dist_ref = max(float(self.mean[9]), 1e-3)   # reference distance during calibration (cm)
        x_all = self.design(allf)
        y_all = np.vstack([gt, ht]) if len(hf) else gt
        # one grid point = weight 1, the whole head stage = HEAD_WEIGHT × number of grid points
        w_head = (HEAD_WEIGHT * len(gf) / len(hf)) if len(hf) else 0.0
        w_all = np.concatenate([np.ones(len(gf)), np.full(len(hf), w_head)])
        # ridge strength chosen by leave-one-grid-point-out cross-validation
        n_g = len(gf)
        best, best_s = float("inf"), 1.0
        for s in (0.03, 0.1, 0.3, 1.0, 3.0):
            errs = []
            for i in range(n_g):
                keep = np.ones(len(x_all), bool)
                keep[i] = False
                coef = self._solve(x_all[keep], y_all[keep], w_all[keep], s)
                errs.append(np.linalg.norm((x_all[i] @ coef - y_all[i]) * [SCREEN_WIDTH, SCREEN_HEIGHT]))
            score = float(np.median(errs))
            if score < best:
                best, best_s = score, s
        self.ridge = best_s
        self.coef = self._solve(x_all, y_all, w_all, best_s)
        # jitter on the head-stage data (how much the prediction spreads while the target is fixed)
        head_spread = 0.0
        if len(hf):
            pred = x_all[n_g:] @ self.coef
            head_spread = float(np.median(np.linalg.norm((pred - ht) * [SCREEN_WIDTH, SCREEN_HEIGHT], axis=1)))
        return best, head_spread

    def predict(self, f):
        return self.design(f)[0] @ self.coef

    def sensitivity(self, f0):
        """Screen shift (px) when each feature changes slightly — head 1°, eye signal 1σ, distance 10%"""
        out = {}
        base = self.predict(f0)
        for name, idx, step in (("head yaw 1deg", 4, 1.0), ("head pitch 1deg", 5, 1.0),
                                ("iris x 1sd", 0, self.scale[0]), ("iris y 1sd", 1, self.scale[1]),
                                ("lean 10%", 9, 0.1 * self.dist_ref)):
            f = f0.copy()
            f[idx] += step
            out[name] = float(np.linalg.norm((self.predict(f) - base) * [SCREEN_WIDTH, SCREEN_HEIGHT]))
        return out


# ------------------------------ Display ------------------------------
def grid_positions(size, lo=0.06, hi=0.94):
    vals = np.linspace(lo, hi, size)
    pts = []
    for row, y in enumerate(vals):
        seq = vals if row % 2 == 0 else vals[::-1]
        pts.extend((float(x), float(y)) for x in seq)
    return pts


def _label(img, text, y, scale=0.8, color=(230, 230, 230)):
    (tw, _), _ = cv2.getTextSize(text, cv2.FONT_HERSHEY_SIMPLEX, scale, 2)
    cv2.putText(img, text, ((img.shape[1] - tw) // 2, y), cv2.FONT_HERSHEY_SIMPLEX, scale, color, 2, cv2.LINE_AA)


HEAD_GUIDE = ["slowly turn your head LEFT and RIGHT", "slowly nod UP and DOWN", "slowly move your head in a CIRCLE",
              "slowly LEAN FORWARD and BACK (toward / away from the screen)"]


def draw_target(kind, target, idx, total, elapsed, settle, collect, n, ok, pred=None):
    img = np.full((SCREEN_HEIGHT, SCREEN_WIDTH, 3), (21, 24, 30), np.uint8)
    tx, ty = int(target[0] * (SCREEN_WIDTH - 1)), int(target[1] * (SCREEN_HEIGHT - 1))
    cv2.circle(img, (tx, ty), 21, (230, 215, 65), -1, cv2.LINE_AA)
    cv2.circle(img, (tx, ty), 6, (255, 255, 255), -1, cv2.LINE_AA)
    prog = float(np.clip((elapsed - settle) / collect, 0, 1))
    cv2.ellipse(img, (tx, ty), (33, 33), -90, 0, int(prog * 360), (90, 210, 125), 4, cv2.LINE_AA)
    if pred is not None:
        px, py = int(np.clip(pred[0], 0, 1) * (SCREEN_WIDTH - 1)), int(np.clip(pred[1], 0, 1) * (SCREEN_HEIGHT - 1))
        cv2.circle(img, (px, py), 13, (90, 225, 100), 3, cv2.LINE_AA)
    titles = {"grid": "CALIBRATION 1/2 - EYES ONLY", "head": "CALIBRATION 2/2 - HEAD MOTION",
              "validate": "ACCURACY TEST", "headtest": "HEAD STABILITY TEST"}
    _label(img, f"{titles[kind]}   {idx}/{total}", int(SCREEN_HEIGHT * .13), 1.0)
    if kind in ("grid", "validate"):
        _label(img, "Keep your head still. Move only your EYES to the yellow dot.", int(SCREEN_HEIGHT * .18))
    else:
        phase = HEAD_GUIDE[min(int(max(elapsed - settle, 0) / (collect / len(HEAD_GUIDE))), len(HEAD_GUIDE) - 1)]
        _label(img, "Keep your EYES on the dot and " + phase, int(SCREEN_HEIGHT * .18), 0.9, (120, 230, 250))
    _label(img, ("Face OK" if ok else "Face / eyes not detected") + f"   samples {n}   ESC: quit",
           int(SCREEN_HEIGHT * .88), .7, (110, 220, 110) if ok else (80, 130, 255))
    cv2.imshow(WINDOW, img)


def draw_tracking(p, raw, ok, msg, stats, debug, fps):
    img = np.full((400, 720, 3), (24, 27, 34), np.uint8)
    cv2.line(img, (360, 0), (360, 400), (80, 80, 80), 1)
    cv2.line(img, (0, 200), (720, 200), (80, 80, 80), 1)
    if p is not None and ok:
        x, y = int(p[0] * 719), int(p[1] * 399)
        cv2.circle(img, (x, y), 10, (80, 215, 90), -1, cv2.LINE_AA)
        if debug and raw is not None:
            rx, ry = int(np.clip(raw[0], 0, 1) * 719), int(np.clip(raw[1], 0, 1) * 399)
            cv2.circle(img, (rx, ry), 6, (180, 160, 250), 1, cv2.LINE_AA)
        cv2.putText(img, f"Gaze ({p[0]:.3f}, {p[1]:.3f})   {fps:.0f} fps", (16, 30),
                    cv2.FONT_HERSHEY_SIMPLEX, .7, (235, 235, 235), 2)
    else:
        cv2.putText(img, msg or "No face", (16, 30), cv2.FONT_HERSHEY_SIMPLEX, .7, (80, 140, 250), 2)
    for k, line in enumerate(stats[-3:]):
        cv2.putText(img, line, (16, 300 + k * 24), cv2.FONT_HERSHEY_SIMPLEX, .55, (235, 235, 235), 1, cv2.LINE_AA)
    cv2.putText(img, "R: recalibrate  V: accuracy  H: head test  D: debug  ESC: quit",
                (12, 388), cv2.FONT_HERSHEY_SIMPLEX, .5, (200, 200, 200), 1)
    cv2.imshow(WINDOW, img)


# ------------------------------ Main ------------------------------
def open_camera():
    """Opens the camera in CAMERA_MODE.
    Note (measured): with DirectShow, MJPG only takes effect if resolution/fps are set first and MJPG afterwards.
    Setting MJPG first opens uncompressed YUY2, dropping 4K to 12 fps and 1080p to 53 fps."""
    w, h, fps = CAMERA_MODES[CAMERA_MODE]
    backends = [cv2.CAP_DSHOW, cv2.CAP_MSMF] if sys.platform == "win32" else [cv2.CAP_ANY]
    for be in backends:
        cam = cv2.VideoCapture(CAMERA_INDEX, be)
        if not cam.isOpened():
            cam.release()
            continue
        cam.set(cv2.CAP_PROP_FRAME_WIDTH, w)
        cam.set(cv2.CAP_PROP_FRAME_HEIGHT, h)
        cam.set(cv2.CAP_PROP_FPS, fps)
        cam.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*"MJPG"))   # must come after the resolution
        cam.set(cv2.CAP_PROP_BUFFERSIZE, 1)
        ok, frame = cam.read()
        if not ok or frame is None:
            cam.release()
            continue
        fcc = int(cam.get(cv2.CAP_PROP_FOURCC))
        fcc_s = "".join(chr((fcc >> 8 * i) & 0xFF) for i in range(4)) if fcc > 0x20202020 else "?"
        print(f"Camera {CAMERA_INDEX} ({cam.getBackendName()}): {frame.shape[1]}x{frame.shape[0]} {fcc_s}, "
              f"mode {CAMERA_MODE} (target {fps} fps)")
        if (frame.shape[1], frame.shape[0]) != (w, h):
            print(f"  WARNING: camera gave {frame.shape[1]}x{frame.shape[0]} instead of {w}x{h}")
        return cam, fps
    raise RuntimeError("Webcam not available: check CAMERA_INDEX / permissions")


class LatestFrame:
    """A separate thread keeps reading the camera and keeps only the 'latest frame'.
    Even if processing (MediaPipe etc.) takes longer than a frame interval, stale frames do not pile up → latency does not accumulate.
    MJPG decoding also happens on this thread (OpenCV releases the GIL, so it runs in parallel with main processing)."""

    def __init__(self, cam):
        import threading
        self.cam = cam
        self.cond = threading.Condition()
        self.frame, self.t, self.seq = None, 0.0, 0
        self.alive = True
        self.thread = threading.Thread(target=self._run, daemon=True)
        self.thread.start()

    def _run(self):
        while self.alive:
            ok, frame = self.cam.read()
            t = time.perf_counter()
            if not ok:
                time.sleep(0.005)
                continue
            with self.cond:
                self.frame, self.t, self.seq = frame, t, self.seq + 1
                self.cond.notify_all()

    def read(self, last_seq, timeout=1.0):
        """Waits for a frame newer than last_seq → (frame, capture time, seq) / on timeout (None, 0, last_seq)"""
        with self.cond:
            if not self.cond.wait_for(lambda: self.seq > last_seq, timeout):
                return None, 0.0, last_seq
            return self.frame, self.t, self.seq

    def stop(self):
        self.alive = False
        self.thread.join(timeout=1.0)


def main():
    if not os.path.exists(MODEL_PATH):
        raise FileNotFoundError(f"Missing MediaPipe model: {MODEL_PATH}")
    cam, cam_fps = open_camera()
    grab = LatestFrame(cam)
    refine = None   # decided from the first frame size
    head_thin = max(1, round(cam_fps / 30))   # head-stage sample thinning: 1 in 2 frames at 60 fps, all at 30 fps
    seq = 0
    opts = vision.FaceLandmarkerOptions(
        base_options=python.BaseOptions(model_asset_path=MODEL_PATH),
        running_mode=vision.RunningMode.VIDEO, num_faces=1,
        output_face_blendshapes=True, output_facial_transformation_matrixes=True,
        min_face_detection_confidence=.6, min_face_presence_confidence=.6, min_tracking_confidence=.6)
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    cv2.namedWindow(WINDOW, cv2.WINDOW_NORMAL)

    grid_pts = grid_positions(GRID_SIZE)
    val_pts = grid_positions(3, .16, .84)
    model = GazeModel()
    fitted = False

    def fullscreen(on):
        cv2.setWindowProperty(WINDOW, cv2.WND_PROP_FULLSCREEN, cv2.WINDOW_FULLSCREEN if on else cv2.WINDOW_NORMAL)
        if not on:
            cv2.resizeWindow(WINDOW, 720, 400)

    # stage state
    stage = "grid"
    idx = 0
    t_dot = time.perf_counter()
    samples = []
    grid_f, grid_t, head_f, head_t = [], [], [], []
    val_err = []
    headtest_preds = []
    stats = []
    debug = False
    fx, fy = OneEuroFilter(SMOOTH_MIN_CUTOFF, SMOOTH_BETA), OneEuroFilter(SMOOTH_MIN_CUTOFF, SMOOTH_BETA)
    last_out = None
    prev_pose, prev_t, head_speed = None, None, 0.0
    t_start = time.perf_counter()
    last_ms = -1
    fps, fps_t, fps_n = 0.0, time.perf_counter(), 0
    fullscreen(True)
    print("V6: 16-dot eye calibration -> head-motion calibration -> 9-dot accuracy -> head stability test")

    def reset_filters():
        nonlocal fx, fy, last_out
        fx, fy = OneEuroFilter(SMOOTH_MIN_CUTOFF, SMOOTH_BETA), OneEuroFilter(SMOOTH_MIN_CUTOFF, SMOOTH_BETA)
        last_out = None

    try:
        with vision.FaceLandmarker.create_from_options(opts) as det:
            while True:
                full, t, seq = grab.read(seq)
                if full is None:
                    raise RuntimeError("Webcam stopped returning frames")
                fh, fw = full.shape[:2]
                if refine is None:
                    refine = (fw >= 2560) if IRIS_REFINE == "auto" else bool(IRIS_REFINE)
                    print(f"Iris refinement on full-res frame: {'ON' if refine else 'OFF'}")
                # MediaPipe runs on the downscaled image (the 4K original only costs more CPU) — mirroring is done on the small image too
                dw = min(DETECT_WIDTH, fw)
                small = cv2.resize(full, (dw, int(fh * dw / fw)), interpolation=cv2.INTER_LINEAR) if dw < fw else full
                small = cv2.flip(small, 1)
                ms = max(int((t - t_start) * 1000), last_ms + 1)   # based on capture time
                last_ms = ms
                res = det.detect_for_video(mp.Image(image_format=mp.ImageFormat.SRGB,
                                                    data=cv2.cvtColor(small, cv2.COLOR_BGR2RGB)), ms)
                # features in the original aspect coordinate space (normalized × original size)
                f, why = extract(res, fw, fh, full if refine else None)
                fps_n += 1
                if t - fps_t >= 1.0:
                    fps, fps_t, fps_n = fps_n / (t - fps_t), t, 0

                # head angular velocity (°/s) — for extra smoothing during fast head turns
                if f is not None:
                    if prev_pose is not None:
                        dps = np.linalg.norm(f[4:6] - prev_pose) / max(t - prev_t, 1e-3)
                        a = 1.0 - math.exp(-max(t - prev_t, 1e-3) / 0.08)   # time-based smoothing (fps independent, τ=80ms)
                        head_speed += a * (dps - head_speed)
                    prev_pose, prev_t = f[4:6].copy(), t

                # ───────── Calibration / check stages ─────────
                if stage in ("grid", "head", "validate", "headtest"):
                    if stage == "grid":
                        pts, settle, collect = grid_pts, SETTLE_SECONDS, COLLECT_SECONDS
                    elif stage == "head":
                        pts, settle, collect = HEAD_TARGETS, HEAD_SETTLE, HEAD_SECONDS
                    elif stage == "validate":
                        pts, settle, collect = val_pts, SETTLE_SECONDS, COLLECT_SECONDS
                    else:
                        pts, settle, collect = [(0.5, 0.5)], HEAD_SETTLE, HEAD_SECONDS
                    el = t - t_dot
                    pred = None
                    if f is not None and fitted and stage in ("validate", "headtest"):
                        raw = model.predict(f)
                        cs = 1.0 / (1.0 + head_speed / HEAD_SPEED_REF)
                        pred = np.array([fx.update(raw[0], t, cs), fy.update(raw[1], t, cs)])
                    if f is not None and el >= settle:
                        if stage == "headtest":
                            if pred is not None:
                                headtest_preds.append(pred.copy())
                        else:
                            samples.append(f)
                    draw_target(stage, pts[idx], idx + 1, len(pts), el, settle, collect,
                                len(headtest_preds) if stage == "headtest" else len(samples), f is not None, pred)
                    need = MIN_SAMPLES if stage in ("grid", "validate") else 20
                    have = len(headtest_preds) if stage == "headtest" else len(samples)
                    if el >= settle + collect and have >= need:
                        if stage == "grid":
                            grid_f.append(np.median(samples, axis=0))
                            grid_t.append(pts[idx])
                        elif stage == "head":
                            kept = samples[::head_thin]          # thinned to reduce inter-frame correlation (fps based)
                            head_f.extend(kept)
                            head_t.extend([pts[idx]] * len(kept))
                        elif stage == "validate":
                            p = model.predict(np.median(samples, axis=0))
                            e = float(np.linalg.norm((p - pts[idx]) * [SCREEN_WIDTH, SCREEN_HEIGHT]))
                            val_err.append(e)
                            print(f"  validation dot {idx + 1}: {e:.0f}px")
                        else:
                            arr = np.asarray(headtest_preds) * [SCREEN_WIDTH, SCREEN_HEIGHT]
                            center = np.median(arr, axis=0)
                            dev = np.linalg.norm(arr - center, axis=1)
                            bias = np.linalg.norm(center - [SCREEN_WIDTH / 2, SCREEN_HEIGHT / 2])
                            line = (f"Head test: jitter median {np.median(dev):.0f}px  p95 {np.percentile(dev, 95):.0f}px"
                                    f"  | offset {bias:.0f}px")
                            print(line)
                            stats.append(line)
                        samples.clear()
                        idx += 1
                        t_dot = t
                        if idx == len(pts):
                            idx = 0
                            if stage == "grid":
                                stage = "head"
                                print("Eye calibration done. Now keep your eyes on each dot and move your head slowly.")
                            elif stage == "head":
                                loo, spread = model.fit(grid_f, grid_t, head_f, head_t)
                                fitted = True
                                sens = model.sensitivity(np.median(np.asarray(grid_f), axis=0))
                                line = f"Fit: LOO median {loo:.0f}px, head-motion spread {spread:.0f}px, ridge {model.ridge}"
                                print(line)
                                print("  sensitivity (px):", {k: round(v) for k, v in sens.items()})
                                stats.append(line)
                                reset_filters()
                                stage = "validate"
                            elif stage == "validate":
                                line = (f"Accuracy: median {np.median(val_err):.0f}px  mean {np.mean(val_err):.0f}px"
                                        f"  p90 {np.percentile(val_err, 90):.0f}px")
                                print(line)
                                stats.append(line)
                                val_err.clear()
                                reset_filters()
                                headtest_preds.clear()
                                stage = "headtest"
                                print("Head stability test: keep looking at the center dot and move your head.")
                            else:
                                stage = "tracking"
                                fullscreen(False)
                                reset_filters()

                # ───────── Tracking ─────────
                else:
                    p = raw = None
                    if f is not None:
                        raw = model.predict(f)
                        cs = 1.0 / (1.0 + head_speed / HEAD_SPEED_REF)
                        p = np.clip([fx.update(float(raw[0]), t, cs), fy.update(float(raw[1]), t, cs)], 0, 1)
                        last_out = p
                    elif last_out is not None and why == "Blink":
                        p = last_out                    # hold the previous position while blinking (no jumps)
                    if p is not None:
                        out = p if OUTPUT_MODE == "normalized" else p * [SCREEN_WIDTH - 1, SCREEN_HEIGHT - 1]
                        sock.sendto(struct.pack("<ff", float(out[0]), float(out[1])), (UDP_IP, UDP_PORT))
                    draw_tracking(p, raw, p is not None, why, stats, debug, fps)

                key = cv2.waitKey(1) & 0xFF
                if key == 27:
                    break
                if stage == "tracking":
                    if key in (ord("r"), ord("R")):
                        stage, idx, t_dot = "grid", 0, t
                        grid_f.clear(); grid_t.clear(); head_f.clear(); head_t.clear(); samples.clear()
                        fitted = False
                        fullscreen(True)
                    elif key in (ord("v"), ord("V")):
                        stage, idx, t_dot = "validate", 0, t
                        samples.clear(); val_err.clear()
                        fullscreen(True)
                    elif key in (ord("h"), ord("H")):
                        stage, idx, t_dot = "headtest", 0, t
                        headtest_preds.clear(); reset_filters()
                        fullscreen(True)
                    elif key in (ord("d"), ord("D")):
                        debug = not debug
                if cv2.getWindowProperty(WINDOW, cv2.WND_PROP_VISIBLE) < 1:
                    break
    finally:
        grab.stop()
        sock.close()
        cam.release()
        cv2.destroyAllWindows()


if __name__ == "__main__":
    main()
