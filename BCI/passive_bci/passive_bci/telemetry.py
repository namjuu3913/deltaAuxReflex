"""Core process ↔ GUI (localhost UDP). The core is unaffected if the GUI freezes or closes.

core → GUI (gui_port, rate_hz): {"type":"frame", "wave":{"t":[...],"x":[[8ch]...]}, "state":{...}, "bands":{...},
                                  "quality":{...}, "z":{...}, "fp1_ptp":..., "calib":{...}, "source":..., "fs":...}
GUI → core (control_port): {"cmd":"set","path":"gating.fp1.threshold_uv","value":120}
                           {"cmd":"channel","index":5,"enabled":true}
                           {"cmd":"calibrate","seconds":10}   {"cmd":"save"}
                           {"cmd":"source","type":"mock"}     {"cmd":"mock_mode","mode":"panic"}
"""
from __future__ import annotations

import json
import socket

import numpy as np

MAX_DGRAM = 60000


class TelemetryServer:
    def __init__(self, gui_port: int, control_port: int):
        self.gui_addr = ("127.0.0.1", gui_port)
        self.out = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.ctl = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.ctl.bind(("127.0.0.1", control_port))
        self.ctl.setblocking(False)

    def send(self, frame: dict) -> None:
        data = json.dumps(frame, separators=(",", ":"), default=_np).encode()
        if len(data) > MAX_DGRAM:      # shrink the waveform if it is too long
            w = frame.get("wave", {})
            for k in ("t", "x"):
                if k in w:
                    w[k] = w[k][-len(w[k]) // 2:]
            data = json.dumps(frame, separators=(",", ":"), default=_np).encode()
        try:
            self.out.sendto(data, self.gui_addr)
        except OSError:
            pass

    def poll_commands(self) -> list[dict]:
        cmds = []
        while True:
            try:
                cmds.append(json.loads(self.ctl.recv(65536)))
            except (BlockingIOError, OSError, ValueError):
                break
        return cmds

    def close(self) -> None:
        self.out.close()
        self.ctl.close()


def _np(o):
    if isinstance(o, np.ndarray):
        return o.tolist()
    if isinstance(o, (np.floating, np.integer)):
        return o.item()
    raise TypeError(type(o))
