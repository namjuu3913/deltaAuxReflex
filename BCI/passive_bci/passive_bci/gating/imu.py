"""VR HMD IMU angular velocity gate (hook) — fast head turns shake the electrodes and add noise, so freeze meanwhile.

Later, when the HMD sends JSON {"wx": deg/s, "wy": ..., "wz": ...} or {"dps": magnitude} over UDP (gating.imu.port),
it blocks for hold_s when the magnitude exceeds threshold_dps. Currently enabled: false in config (no socket is opened).
"""
from __future__ import annotations

import json
import math
import socket

import numpy as np

from ..config import Config


class ImuGate:
    name = "imu_rotation"

    def __init__(self, cfg: Config):
        self.cfg = cfg
        self.sock: socket.socket | None = None
        self._until = -1.0
        self.last_dps = 0.0

    def _ensure_socket(self) -> None:
        if self.sock is None:
            self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            self.sock.bind(("127.0.0.1", int(self.cfg.get("gating.imu.port", 5021))))
            self.sock.setblocking(False)

    def feed(self, dps: float, t: float) -> None:
        """Direct angular velocity input (for tests or other input sources)."""
        self.last_dps = dps
        if dps > float(self.cfg.get("gating.imu.threshold_dps", 60.0)):
            self._until = t + float(self.cfg.get("gating.imu.hold_s", 0.3))

    def update(self, t: float, filt: np.ndarray, fs: float, **_) -> bool:
        if not self.cfg.get("gating.imu.enabled", False):
            return False
        self._ensure_socket()
        while True:
            try:
                msg = json.loads(self.sock.recv(2048))
            except (BlockingIOError, OSError, ValueError):
                break
            dps = msg.get("dps")
            if dps is None:
                dps = math.sqrt(sum(float(msg.get(k, 0.0)) ** 2 for k in ("wx", "wy", "wz")))
            self.feed(float(dps), t)
        return t < self._until

    def close(self) -> None:
        if self.sock:
            self.sock.close()
            self.sock = None
