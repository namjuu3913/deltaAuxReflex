"""QHD gaze tracker V6 (head-motion compensated): MediaPipe iris + blendshapes + 3D head pose.

목표: 눈동자로 조준하되, 머리 움직임(호흡/미세 흔들림/의도적 고개 돌림)이 커서를 흔들지 않게.

V5에서 머리 움직임이 노이즈가 되던 이유와 V6의 대응
  1) 회귀에 머리 각도/위치가 들어가지만 캘리브레이션 중 머리는 거의 고정 → 머리 계수가 잡음에 맞춰져
     작은 고개 움직임도 커서를 엉뚱하게 움직임.
     → 머리 보정 단계 추가: 점 하나를 계속 보면서 고개를 천천히 움직이는 데이터를 함께 학습.
        "목표는 그대로인데 머리/눈이 바뀐다"는 관계를 직접 배워서 머리 움직임이 상쇄됨.
  2) 머리 자세를 CNN이 매 프레임 크롭에서 다시 추정 → 흔들림.
     → MediaPipe facial transformation matrix(얼굴 메쉬 전체에 맞춘 3D 강체 자세) 사용: 훨씬 안정적.
  3) 눈 신호가 카메라 기준이라 머리 회전이 섞임.
     → 머리 기준 눈 신호 2종: 눈꼬리 축 기준 홍채 위치(roll 보정) + 블렌드셰이프 eyeLook*(머리와 무관한 안구 회전).
  4) 빠른 고개 회전 중에는 모션 블러로 랜드마크가 흔들림 → 그때만 출력 평활화를 강하게.

Install: pip install opencv-python mediapipe numpy      (OpenVINO 불필요)
face_landmarker.task 를 이 파일 옆에 둘 것.

Controls (tracking 창)
  ESC: 종료   R: 재캘리브레이션   V: 9점 정확도 검사   H: 머리 흔들림 검사   D: 디버그(보정 전 원시값 표시)

UDP: float32 x2 little-endian ('<ff'), 기본 0~1 정규화 화면 좌표 → 127.0.0.1:4242 (Godot GazeReticle).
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

# ------------------------------ 설정 ------------------------------
SCREEN_WIDTH, SCREEN_HEIGHT = 2560, 1440
CAMERA_INDEX = 0
# 카메라 모드: "1080p60" (지연 최소, 권장) 또는 "4k30" (홍채 화소 4배, 프레임 간격 33ms)
CAMERA_MODE = "1080p60"
CAMERA_MODES = {"1080p60": (1920, 1080, 60), "4k30": (3840, 2160, 30), "720p60": (1280, 720, 60)}
# MediaPipe에는 이 폭으로 줄여서 넣음 (모델이 내부적으로 얼굴을 작은 크기로 잘라 쓰므로 4K 원본은 CPU만 소모)
DETECT_WIDTH = 1280
# 원본 해상도 눈 영역에서 홍채 중심 정밀 보정 (실험용): "auto" = 원본 폭 2560 이상(4K)일 때만, True/False 강제
# 실측(이 카메라): 켜면 프레임 간 홍채 신호 떨림이 오히려 커짐 (1080p x 10.6→12.1, y 4.7→7.2 / 4K y 4.2→7.4)
# → 기본 끔. MediaPipe 홍채 랜드마크가 더 안정적.
IRIS_REFINE = False
UDP_IP, UDP_PORT = "127.0.0.1", 4242
OUTPUT_MODE = "normalized"            # "normalized"(0~1) 또는 "pixels"

GRID_SIZE = 4                         # 4x4 = 16점 (머리 고정, 눈만 움직임)
SETTLE_SECONDS = 0.7
COLLECT_SECONDS = 0.9
MIN_SAMPLES = 12

# 머리 보정 단계: 이 점들을 보면서 고개를 천천히 움직임 (좌우 → 상하 → 원)
HEAD_TARGETS = [(0.5, 0.5), (0.22, 0.5), (0.78, 0.5), (0.5, 0.22), (0.5, 0.78)]
HEAD_SECONDS = 6.0                    # 점마다 머리를 움직이는 시간 (좌우 → 상하 → 원 → 앞뒤, 각 1.5초)
HEAD_SETTLE = 0.8
HEAD_WEIGHT = 1.0                     # 머리 단계 전체 가중치 (격자 점 전체 대비)

# 출력 필터 (정규화 좌표 단위). 응시 중엔 MIN_CUTOFF로 강하게, 도약(saccade) 시 BETA로 빠르게.
SMOOTH_MIN_CUTOFF = 1.2
SMOOTH_BETA = 0.35
# 고개를 빠르게 돌릴 때(°/s) 추가 평활화: cutoff /= 1 + head_speed / HEAD_SPEED_REF
HEAD_SPEED_REF = 60.0

BLINK_OPENNESS = 0.085                # 눈 뜸 비율이 이보다 작으면 깜빡임 → 직전 출력 유지
WINDOW = "Gaze V6 (head compensated)"
MODEL_PATH = os.path.join(os.path.dirname(os.path.abspath(__file__)), "face_landmarker.task")
# ------------------------------------------------------------------

# 특징 벡터 인덱스
EYE = slice(0, 4)     # iris_x, iris_y, bs_x, bs_y   (머리 기준 눈 회전)
HEAD = slice(4, 10)   # yaw, pitch, roll (deg), pos_x, pos_y (카메라 대비 각위치), dist (cm)
N_FEAT = 10
# 표준화 하한: 거의 변하지 않는 특징의 잡음이 증폭되지 않게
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


# ------------------------------ 특징 추출 ------------------------------
def _pt(lm, i, w, h):
    return np.array([lm[i].x * w, lm[i].y * h], dtype=np.float64)


def _eye(lm, outer, inner, upper, lower, iris, w, h, iris_xy=None):
    """눈꼬리 축 기준 홍채 위치 (roll에 무관). 반환 (x, y, 눈 너비, 뜸 비율) 또는 None
    iris_xy: 정밀 보정된 홍채 중심 (정규화 좌표). None이면 MediaPipe 값"""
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
    fwd = r @ np.array([0.0, 0.0, 1.0])          # 얼굴 정면 방향
    yaw = math.degrees(math.atan2(fwd[0], fwd[2]))
    pitch = math.degrees(math.atan2(-fwd[1], math.hypot(fwd[0], fwd[2])))
    roll = math.degrees(math.atan2(r[1, 0], r[0, 0]))
    dist = max(abs(t[2]), 1e-3)
    return yaw, pitch, roll, t[0] / dist, t[1] / dist, dist


def blend_gaze(blendshapes):
    """eyeLook* 블렌드셰이프 → 머리 기준 눈 회전 (x: 피험자 기준 좌우, y: 상하)"""
    s = {c.category_name: c.score for c in blendshapes}
    bx = ((s.get("eyeLookOutLeft", 0) - s.get("eyeLookInLeft", 0))
          + (s.get("eyeLookInRight", 0) - s.get("eyeLookOutRight", 0))) * 0.5
    by = ((s.get("eyeLookUpLeft", 0) - s.get("eyeLookDownLeft", 0))
          + (s.get("eyeLookUpRight", 0) - s.get("eyeLookDownRight", 0))) * 0.5
    return bx, by


def refine_iris(full, lm, c_idx, e_idx):
    """원본(좌우반전 전) 고해상도 프레임의 눈 영역에서 홍채 중심을 다시 계산 → 반전 좌표계의 정규화 (x, y)

    MediaPipe 홍채 원(중심 + 테두리 4점) 안에서 어두운 화소의 가중 무게중심을 구함.
    눈꺼풀/반사광에 흔들리지 않게: 원 안쪽만, 어두운 쪽 35%만, 이동량은 반지름의 35%로 제한.
    해상도가 부족하거나 실패하면 None (→ MediaPipe 값 사용).
    """
    H, W = full.shape[:2]
    # 랜드마크는 좌우반전 영상 기준 → 원본 x = (1 - x) * W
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
    """→ (특징 벡터, 상태 문자열). 얼굴 없음/깜빡임이면 (None, 이유)
    full: 원본 고해상도 프레임(반전 전). 주면 홍채 중심을 정밀 보정"""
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
    # 고개를 돌리면 먼 쪽 눈이 작아져 잡음이 커짐 → 눈 너비로 가중 평균
    wl, wr = left[2], right[2]
    ix = (left[0] * wl + right[0] * wr) / (wl + wr)
    iy = (left[1] * wl + right[1] * wr) / (wl + wr)
    bx, by = blend_gaze(result.face_blendshapes[0]) if result.face_blendshapes else (0.0, 0.0)
    if not result.facial_transformation_matrixes:
        return None, "Head pose unavailable"
    pose = head_pose(result.facial_transformation_matrixes[0])
    f = np.array([ix, iy, bx, by, *pose], dtype=np.float64)
    return (f, "") if np.isfinite(f).all() else (None, "Invalid features")


# ------------------------------ 회귀 모델 ------------------------------
class GazeModel:
    """가중 릿지 회귀: 화면 좌표 = W · [1, 표준화 특징, 눈 2차항, 거리 상호작용항]

    거리 상호작용항: 화면 위 위치 ≈ 거리 × tan(시선 각도) 이므로 거리 변화는 덧셈이 아니라 곱셈으로 작용.
    (화면에 다가가면 같은 시선 각도가 화면에서 더 짧은 거리, 멀어지면 더 긴 거리)
    → 시선 각도를 이루는 신호(눈 회전 x/y, 머리 yaw/pitch)에 거리 비율 변화 (거리/기준거리 - 1)를 곱한 항 추가.
    """
    LEAN_UNIT = 0.10   # 거리 비율 변화 10% = 1 (다른 표준화 특징과 비슷한 크기로 맞춰 릿지가 공정하게 작용)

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
        self.dist_ref = max(float(self.mean[9]), 1e-3)   # 캘리브레이션 중 기준 거리 (cm)
        x_all = self.design(allf)
        y_all = np.vstack([gt, ht]) if len(hf) else gt
        # 격자 점 하나 = 가중치 1, 머리 단계 전체 = HEAD_WEIGHT × 격자 점 수
        w_head = (HEAD_WEIGHT * len(gf) / len(hf)) if len(hf) else 0.0
        w_all = np.concatenate([np.ones(len(gf)), np.full(len(hf), w_head)])
        # 릿지 강도는 격자 점 하나씩 빼고 맞추는 교차검증으로 선택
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
        # 머리 단계 데이터에서의 흔들림(목표 고정인데 예측이 얼마나 퍼지는지)
        head_spread = 0.0
        if len(hf):
            pred = x_all[n_g:] @ self.coef
            head_spread = float(np.median(np.linalg.norm((pred - ht) * [SCREEN_WIDTH, SCREEN_HEIGHT], axis=1)))
        return best, head_spread

    def predict(self, f):
        return self.design(f)[0] @ self.coef

    def sensitivity(self, f0):
        """특징을 하나씩 조금 바꿨을 때 화면 이동량(px) — 머리 1°, 눈 신호 1σ, 거리 10% 기준"""
        out = {}
        base = self.predict(f0)
        for name, idx, step in (("head yaw 1deg", 4, 1.0), ("head pitch 1deg", 5, 1.0),
                                ("iris x 1sd", 0, self.scale[0]), ("iris y 1sd", 1, self.scale[1]),
                                ("lean 10%", 9, 0.1 * self.dist_ref)):
            f = f0.copy()
            f[idx] += step
            out[name] = float(np.linalg.norm((self.predict(f) - base) * [SCREEN_WIDTH, SCREEN_HEIGHT]))
        return out


# ------------------------------ 화면 표시 ------------------------------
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


# ------------------------------ 메인 ------------------------------
def open_camera():
    """카메라를 CAMERA_MODE로 연다.
    주의(실측): DirectShow는 해상도/fps를 먼저 정하고 MJPG를 나중에 지정해야 MJPG가 적용됨.
    MJPG를 먼저 지정하면 무압축 YUY2로 열려 4K가 12fps, 1080p가 53fps로 떨어짐."""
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
        cam.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*"MJPG"))   # 반드시 해상도 다음에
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
    """별도 스레드가 카메라를 계속 읽어 '가장 최근 프레임'만 보관.
    처리(MediaPipe 등)가 프레임 간격보다 길어져도 밀린 프레임이 쌓이지 않음 → 지연이 누적되지 않음.
    MJPG 디코딩도 이 스레드에서 일어남 (OpenCV가 GIL을 놓으므로 메인 처리와 병렬)."""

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
        """last_seq보다 새 프레임을 기다려 반환 → (frame, 촬영 시각, seq) / 시간 초과면 (None, 0, last_seq)"""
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
    refine = None   # 첫 프레임 크기 보고 결정
    head_thin = max(1, round(cam_fps / 30))   # 머리 단계 샘플 솎기: 60fps면 2프레임에 1개, 30fps면 전부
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

    # 단계 상태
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
                # MediaPipe는 축소본에서 (원본 4K는 CPU만 더 듦) — 좌우반전도 작은 영상에서
                dw = min(DETECT_WIDTH, fw)
                small = cv2.resize(full, (dw, int(fh * dw / fw)), interpolation=cv2.INTER_LINEAR) if dw < fw else full
                small = cv2.flip(small, 1)
                ms = max(int((t - t_start) * 1000), last_ms + 1)   # 촬영 시각 기준
                last_ms = ms
                res = det.detect_for_video(mp.Image(image_format=mp.ImageFormat.SRGB,
                                                    data=cv2.cvtColor(small, cv2.COLOR_BGR2RGB)), ms)
                # 특징은 원본 비율의 좌표계에서 (정규화 좌표 × 원본 크기)
                f, why = extract(res, fw, fh, full if refine else None)
                fps_n += 1
                if t - fps_t >= 1.0:
                    fps, fps_t, fps_n = fps_n / (t - fps_t), t, 0

                # 머리 각속도 (°/s) — 빠른 고개 회전 시 추가 평활화용
                if f is not None:
                    if prev_pose is not None:
                        dps = np.linalg.norm(f[4:6] - prev_pose) / max(t - prev_t, 1e-3)
                        a = 1.0 - math.exp(-max(t - prev_t, 1e-3) / 0.08)   # 시간 기준 평활(fps 무관, τ=80ms)
                        head_speed += a * (dps - head_speed)
                    prev_pose, prev_t = f[4:6].copy(), t

                # ───────── 캘리브레이션 / 검사 단계 ─────────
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
                            kept = samples[::head_thin]          # 프레임 간 상관 줄이려 솎음 (fps 기준)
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

                # ───────── 추적 ─────────
                else:
                    p = raw = None
                    if f is not None:
                        raw = model.predict(f)
                        cs = 1.0 / (1.0 + head_speed / HEAD_SPEED_REF)
                        p = np.clip([fx.update(float(raw[0]), t, cs), fy.update(float(raw[1]), t, cs)], 0, 1)
                        last_out = p
                    elif last_out is not None and why == "Blink":
                        p = last_out                    # 깜빡임 동안은 직전 위치 유지 (튀지 않게)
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
