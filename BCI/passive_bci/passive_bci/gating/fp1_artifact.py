"""artifact 역할 채널(Fp1, 눈썹 위)의 진폭 스파이크 → 일정 시간 동결.

최근 window_s 동안 피크-피크가 "유효 임계값"을 넘으면 스파이크. 마지막 스파이크 후 hold_s 동안 막음.
유효 임계값 = max(threshold_uv, adaptive_k × 최근 adaptive_window_s 동안 피크-피크의 중앙값)
  → 사람 · 전극 상태마다 다른 평소 진폭(느린 드리프트 · 안구 움직임)은 넘기고, 그보다 확 튀는 것만 잡는다.
  (실측: 이마 건식 전극에서 평소 0.25초 피크-피크 중앙값 ≈ 94 µV — 고정 100 µV면 거의 항상 막힘)
밴드파워 세그먼트 제외도 같은 기준 × segment_factor (1초 세그먼트는 0.25초 창보다 피크-피크가 큼).
"""
from __future__ import annotations

from collections import deque

import numpy as np

from ..config import Config


class Fp1ArtifactGate:
    name = "fp1_spike"

    def __init__(self, cfg: Config):
        self.cfg = cfg
        self._until = -1.0
        self.last_ptp = 0.0
        self.effective_threshold = float(cfg.get("gating.fp1.threshold_uv", 150.0))
        self._hist: deque = deque()

    def segment_threshold(self) -> float:
        g = self.cfg.get("gating.fp1", {})
        if not g.get("enabled", True):
            return 0.0
        return self.effective_threshold * float(g.get("segment_factor", 1.6))

    def update(self, t: float, filt: np.ndarray, fs: float, **_) -> bool:
        g = self.cfg.get("gating.fp1", {})
        if not g.get("enabled", True):
            return False
        cols = [c["index"] - 1 for c in self.cfg.channel_by_role("artifact")]
        n = int(float(g.get("window_s", 0.25)) * fs)
        if cols and len(filt) >= 2:
            w = filt[-n:, cols]
            self.last_ptp = float((w.max(axis=0) - w.min(axis=0)).max())
            # 평소 수준 (스파이크로 막힌 순간은 빼고 모음 → 깜빡임이 잦아도 임계값이 따라 올라가지 않게)
            if t >= self._until:
                self._hist.append((t, self.last_ptp))
            horizon = float(g.get("adaptive_window_s", 30.0))
            while self._hist and t - self._hist[0][0] > horizon:
                self._hist.popleft()
            floor = float(g.get("threshold_uv", 150.0))
            k = float(g.get("adaptive_k", 2.5))
            if k > 0 and len(self._hist) >= 20:
                self.effective_threshold = max(floor, k * float(np.median([p for _, p in self._hist])))
            else:
                self.effective_threshold = floor
            if self.last_ptp > self.effective_threshold:
                self._until = t + float(g.get("hold_s", 0.5))
        return t < self._until

    def close(self) -> None:
        pass
