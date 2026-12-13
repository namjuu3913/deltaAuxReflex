"""VR HMD IMU 각속도 게이트 (훅) — 머리를 빠르게 돌리면 전극이 흔들려 잡음이 커지므로 그동안 동결.

나중에 HMD 쪽이 UDP(gating.imu.port)로 JSON {"wx": deg/s, "wy": ..., "wz": ...} 또는 {"dps": 크기}를 보내면
크기가 threshold_dps를 넘을 때 hold_s 동안 막는다. 지금은 config에서 enabled: false (소켓도 안 엶).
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
        """직접 각속도를 넣는 경로 (테스트 · 다른 입력 연결용)."""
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
