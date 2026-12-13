"""EMG gate (frowning, forehead/jaw tension).

Frowning produces broadband forehead muscle noise (20–100 Hz+), part of which leaks straight into low beta (13–20 Hz)
and raises the panic score. So the 30–95 Hz band power (60 Hz notched) is checked per channel:
  - if it spikes well above normal, state updates are frozen (hold_s)
  - 1 s band power segments with strong EMG are excluded (pipeline → band_powers)
  - for override.emg_clear_s after the last EMG, nothing counts as an override basis (estimator)
threshold = max(floor_uv, adaptive_k × that channel's typical EMG RMS median) — normal muscle level differs per person and electrode.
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
        self.rms: dict[int, float] = {}          # column → EMG RMS over the last window_s (µV)
        self.threshold: dict[int, float] = {}    # column → effective threshold
        self.level = 0.0                          # max(rms / threshold) — 1 or more means muscle noise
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
        """Seconds since the last muscle noise."""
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
            if t >= self._until:                  # values during muscle noise are not added to "normal"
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
