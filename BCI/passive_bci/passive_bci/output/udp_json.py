"""상태 JSON을 UDP로 송신 (게임 Godot / 나중의 UE5 등, config.output.targets).

메시지 예 (갱신마다 1개, 기본 10 Hz):
{"v":1,"t":1795.12,"seq":812,"panic":0.81,"relax":0.12,"load":0.40,"label":"PANIC",
 "gated":false,"gate_reasons":[],"calibrated":true,"quality":{"F3":"ok","F4":"ok","Fz":"ok","Fp1":"ok",...},
 "override":{"eligible":true,"level":0.81,"held_s":2.3,
             "reason":"pilot EEG panic 0.81 above 0.70 for 2.3 s (calibrated, signal ok)"}}
override.reason은 영어 한 줄 → 게임이 AI 개입 근거로 기록하고, NIL/LLM 상황 문장에 그대로 넣을 수 있다.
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
