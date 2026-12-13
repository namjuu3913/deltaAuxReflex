"""근전도(EMG, 찡그림 · 이마/턱 힘) 게이트.

찡그리면 이마 근육의 넓은 대역 잡음(20~100 Hz+)이 생기고, 그중 일부가 로우베타(13~20 Hz)에 그대로 섞여
panic 점수를 올린다. 그래서 30~95 Hz(60 Hz 노치) 대역 세기를 채널마다 따로 보고:
  - 평소보다 크게 튀면 상태 갱신 동결 (hold_s)
  - 밴드파워 1초 세그먼트 중 EMG가 큰 것은 제외 (pipeline → band_powers)
  - 마지막 EMG 이후 override.emg_clear_s 동안은 오버라이드 근거로 쓰지 않음 (estimator)
임계값 = max(floor_uv, adaptive_k × 그 채널의 평소 EMG RMS 중앙값) — 사람 · 전극마다 평소 근육 수준이 달라서.
"""
from __future__ import annotations

from collections import deque

import numpy as np

from ..config import Config


class EmgGate:
    name = "emg"

    def __init__(self, cfg: Config):
        self.cfg = cfg
        self._until = -1.0
        self.last_spike_t = -1e9
        self.rms: dict[int, float] = {}          # 열 번호 → 최근 window_s EMG RMS (µV)
        self.threshold: dict[int, float] = {}    # 열 번호 → 유효 임계값
        self.level = 0.0                          # max(rms / 임계값) — 1 이상이면 근육 잡음
        self._hist: dict[int, deque] = {}

    def columns(self) -> list[int]:
        return [c["index"] - 1 for c in self.cfg.enabled_channels() if c.get("role") != "none"]

    def segment_limits(self, cols: list[int]) -> np.ndarray | None:
        g = self.cfg.get("gating.emg", {})
        if not g.get("enabled", True) or not self.threshold:
            return None
        f = float(g.get("segment_factor", 1.0))
        return np.array([self.threshold.get(c, np.inf) * f for c in cols])

    def recent(self, t: float) -> float:
        """마지막 근육 잡음 이후 지난 시간 (초)."""
        return t - self.last_spike_t

    def update(self, t: float, filt: np.ndarray, fs: float, emg: np.ndarray | None = None, **_) -> bool:
        g = self.cfg.get("gating.emg", {})
        if not g.get("enabled", True) or emg is None or len(emg) < 4:
            self.level = 0.0
            return False
        n = int(float(g.get("window_s", 0.5)) * fs)
        w = emg[-n:]
        floor = float(g.get("floor_uv", 10.0))
        k = float(g.get("adaptive_k", 2.0))
        horizon = float(g.get("adaptive_window_s", 30.0))
        spike = False
        level = 0.0
        for col in self.columns():
            r = float(np.sqrt(np.mean(w[:, col] ** 2)))
            self.rms[col] = r
            h = self._hist.setdefault(col, deque())
            if t >= self._until:                  # 근육 잡음 중인 값은 "평소"에 넣지 않음
                h.append((t, r))
            while h and t - h[0][0] > horizon:
                h.popleft()
            thr = max(floor, k * float(np.median([v for _, v in h]))) if k > 0 and len(h) >= 20 else max(floor, r * 3)
            self.threshold[col] = thr
            level = max(level, r / thr)
            if r > thr:
                spike = True
        self.level = level
        if spike:
            self._until = t + float(g.get("hold_s", 1.0))
            self.last_spike_t = t
        return t < self._until

    def close(self) -> None:
        pass
