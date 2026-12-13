"""OpenBCI Cyton 33바이트 패킷 직접 파싱 (BrainFlow 없이) + UDP 수신.

지금 펌웨어는 TCP(WiFi Shield 방식)라 기본은 cyton_wifi(BrainFlow)를 쓴다.
펌웨어를 UDP로 바꾸면 source.type: raw_udp 로 이 수신기를 쓴다 (포트 source.udp_port).

패킷: [0]=0xA0, [1]=샘플 번호, [2..25]=8채널 × 24비트 부호 있는 정수(빅엔디안), [26..31]=aux, [32]=0xC0~0xC6
µV = count × 4.5 V / (2^23 − 1) / gain × 1e6
"""
from __future__ import annotations

import socket
import time

import numpy as np

from ..config import Config
from ..types import N_CHANNELS, EEGChunk
from .base import EEGSource

PACKET_SIZE = 33
START = 0xA0


def parse_packets(buf: bytes, gain: float) -> tuple[np.ndarray, bytes]:
    """바이트열에서 완전한 패킷을 모두 꺼냄. 반환: (n, 8) µV, 남은 바이트."""
    scale = 4.5 / 8388607.0 / gain * 1e6
    rows = []
    i = 0
    while i + PACKET_SIZE <= len(buf):
        if buf[i] != START or (buf[i + 32] & 0xF0) != 0xC0:
            i += 1          # 동기 다시 맞추기
            continue
        p = buf[i:i + PACKET_SIZE]
        ch = []
        for k in range(N_CHANNELS):
            b = p[2 + 3 * k: 5 + 3 * k]
            v = (b[0] << 16) | (b[1] << 8) | b[2]
            if v & 0x800000:
                v -= 1 << 24
            ch.append(v * scale)
        rows.append(ch)
        i += PACKET_SIZE
    data = np.array(rows, dtype=float).reshape(-1, N_CHANNELS)
    return data, buf[i:]


class RawUdpSource(EEGSource):
    name = "raw_udp"

    def __init__(self, cfg: Config):
        super().__init__(cfg)
        self.gain = float(cfg.get("board.pga_gain", 24))
        self.port = int(cfg.get("source.udp_port", 5013))
        self.sock: socket.socket | None = None
        self._rest = b""

    def start(self) -> None:
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind(("0.0.0.0", self.port))
        self.sock.setblocking(False)

    def stop(self) -> None:
        if self.sock:
            self.sock.close()
            self.sock = None

    def read(self) -> EEGChunk | None:
        if not self.sock:
            return None
        buf = self._rest
        while True:
            try:
                buf += self.sock.recv(65536)
            except (BlockingIOError, OSError):
                break
        data, self._rest = parse_packets(buf, self.gain)
        if len(data) == 0:
            return None
        now = time.time()
        t = now - (len(data) - 1 - np.arange(len(data))) / self.fs
        return EEGChunk(t=t, data=data, fs=self.fs)
