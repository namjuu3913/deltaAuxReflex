"""Amplitude spikes on the artifact-role channel (Fp1, above the eyebrow) → freeze for a while.

A spike is when the peak-to-peak over the last window_s exceeds the "effective threshold". Blocks for hold_s after the last spike.
effective threshold = max(threshold_uv, adaptive_k × median peak-to-peak over the last adaptive_window_s)
  → lets through the normal amplitude, which differs per person and electrode (slow drift, eye movement), and only catches sharp jumps.
  (measured: on dry forehead electrodes the typical 0.25 s peak-to-peak median ≈ 94 µV — a fixed 100 µV would almost always block)
Band power segment exclusion uses the same threshold × segment_factor (a 1 s segment has a larger peak-to-peak than a 0.25 s window).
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
            # normal level (collected excluding blocked moments → frequent blinks do not drag the threshold up)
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
