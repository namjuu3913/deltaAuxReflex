"""recorder가 만든 *_raw.csv를 실시간 속도로 재생 (같은 세션을 설정만 바꿔 다시 돌려 볼 때)."""
from __future__ import annotations

import time

import numpy as np

from ..config import Config
from ..types import N_CHANNELS, EEGChunk
from .base import EEGSource


class ReplaySource(EEGSource):
    name = "replay"

    def __init__(self, cfg: Config, realtime: bool = True, chunk_s: float = 0.04):
        super().__init__(cfg)
        self.realtime = realtime
        self.chunk_s = chunk_s
        path = cfg.resolve(cfg.get("source.replay_file", ""))
        arr = np.loadtxt(path, delimiter=",", skiprows=1)
        self.t = arr[:, 0]
        self.data = arr[:, 1:1 + N_CHANNELS]
        if len(self.t) > 1:
            self.fs = float(round(1.0 / np.median(np.diff(self.t))))
        self.i = 0
        self._wall0 = 0.0

    def start(self) -> None:
        self._wall0 = time.time()
        self.i = 0

    def stop(self) -> None:
        pass

    def read(self) -> EEGChunk | None:
        if self.i >= len(self.t):
            return None
        if self.realtime:
            end = int(np.searchsorted(self.t, self.t[0] + (time.time() - self._wall0)))
        else:
            end = self.i + int(round(self.chunk_s * self.fs))
        end = min(end, len(self.t))
        if end <= self.i:
            return None
        sl = slice(self.i, end)
        self.i = end
        return EEGChunk(t=self.t[sl].copy(), data=self.data[sl].copy(), fs=self.fs)
