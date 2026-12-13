"""Streaming filters — 1–30 Hz band-pass + 60 Hz notch. Filter state (zi) is kept between chunks so they join seamlessly."""
from __future__ import annotations

import numpy as np
from scipy import signal


class StreamFilter:
    def __init__(self, fs: float, n_ch: int, band: tuple[float, float], notch_hz: float, notch_q: float):
        lo, hi = band
        hi = min(hi, fs * 0.45)
        sos = signal.butter(4, [lo, hi], btype="bandpass", fs=fs, output="sos")
        if notch_hz and notch_hz < fs / 2:
            b, a = signal.iirnotch(notch_hz, notch_q, fs=fs)
            sos = np.vstack([sos, signal.tf2sos(b, a)])
        self.sos = sos
        self.n_ch = n_ch
        self.zi: np.ndarray | None = None

    def process(self, x: np.ndarray) -> np.ndarray:
        """x: (n, ch) → filtered (n, ch)."""
        if len(x) == 0:
            return x
        if self.zi is None:
            # seed the initial state with the first sample so the DC offset (tens of thousands of µV) does not cause a large transient
            zi0 = signal.sosfilt_zi(self.sos)                       # (sections, 2)
            self.zi = zi0[:, :, None] * x[0][None, None, :]         # (sections, 2, ch) — axis=0 convention
        y, self.zi = signal.sosfilt(self.sos, x, axis=0, zi=self.zi)
        return y
