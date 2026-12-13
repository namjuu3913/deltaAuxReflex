"""Artifact gating — if any gate blocks, state updates are frozen (Hold)."""
from __future__ import annotations

from typing import Protocol

import numpy as np

from ..config import Config
from ..types import GateStatus


class Gate(Protocol):
    name: str

    def update(self, t: float, filt: np.ndarray, fs: float, **extra) -> bool:
        """t: current time, filt: recent 1–30 Hz signal (n, 8), extra: emg=(n, 8) 30–95 Hz etc. Returns whether to block now."""
        ...

    def close(self) -> None: ...


class GateManager:
    def __init__(self, cfg: Config):
        from .emg import EmgGate
        from .fp1_artifact import Fp1ArtifactGate
        from .imu import ImuGate
        self.cfg = cfg
        self.fp1 = Fp1ArtifactGate(cfg)
        self.emg = EmgGate(cfg)
        self.gates: list[Gate] = [self.fp1, self.emg, ImuGate(cfg)]

    def update(self, t: float, filt: np.ndarray, fs: float, **extra) -> GateStatus:
        reasons = [g.name for g in self.gates if g.update(t, filt, fs, **extra)]
        return GateStatus(blocked=bool(reasons), reasons=reasons)

    def close(self) -> None:
        for g in self.gates:
            g.close()
