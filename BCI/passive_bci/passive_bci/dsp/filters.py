"""스트리밍 필터 — 1~30 Hz 밴드패스 + 60 Hz 노치. 청크 사이 상태(zi)를 유지해 이어 붙여도 끊김 없음."""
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
        """x: (n, ch) → 필터된 (n, ch)."""
        if len(x) == 0:
            return x
        if self.zi is None:
            # 첫 샘플 값으로 초기 상태를 잡아 DC 오프셋(수만 µV)이 큰 과도응답을 만들지 않게
            zi0 = signal.sosfilt_zi(self.sos)                       # (sections, 2)
            self.zi = zi0[:, :, None] * x[0][None, None, :]         # (sections, 2, ch) — axis=0 규약
        y, self.zi = signal.sosfilt(self.sos, x, axis=0, zi=self.zi)
        return y
