"""Sends the state JSON over UDP (game Godot / later UE5 etc., config.output.targets).

Example message (one per update, default 10 Hz):
{"v":1,"t":1795.12,"seq":812,"panic":0.81,"relax":0.12,"load":0.40,"label":"PANIC",
 "gated":false,"gate_reasons":[],"calibrated":true,"quality":{"F3":"ok","F4":"ok","Fz":"ok","Fp1":"ok",...},
 "override":{"eligible":true,"level":0.81,"held_s":2.3,
             "reason":"pilot EEG panic 0.81 above 0.70 for 2.3 s (calibrated, signal ok)"}}
override.reason is one line of English → the game logs it as the AI intervention basis and can put it straight into NIL/LLM situation text.
"""
from __future__ import annotations

import json
import socket

from ..config import Config
from ..types import StateEstimate


class UdpJsonOutput:
    def __init__(self, cfg: Config):
        self.cfg = cfg
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sent = 0
        self.errors = 0

    def send(self, est: StateEstimate) -> None:
        payload = json.dumps(est.to_json_dict(bool(self.cfg.get("output.include_bands", False))),
                             separators=(",", ":")).encode()
        for tgt in self.cfg.get("output.targets", []):
            if not tgt.get("enabled"):
                continue
            try:
                self.sock.sendto(payload, (tgt["host"], int(tgt["port"])))
                self.sent += 1
            except OSError:
                self.errors += 1

    def close(self) -> None:
        self.sock.close()
