"""Direct parsing of OpenBCI Cyton 33-byte packets (without BrainFlow) + UDP receiver.

The current firmware uses TCP (WiFi Shield style), so cyton_wifi (BrainFlow) is the default.
If the firmware is switched to UDP, use this receiver with source.type: raw_udp (port source.udp_port).

Packet: [0]=0xA0, [1]=sample number, [2..25]=8 channels × 24-bit signed int (big-endian), [26..31]=aux, [32]=0xC0~0xC6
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
    """Extract all complete packets from the byte stream. Returns: (n, 8) µV, leftover bytes."""
    scale = 4.5 / 8388607.0 / gain * 1e6
    rows = []
    i = 0
    while i + PACKET_SIZE <= len(buf):
        if buf[i] != START or (buf[i + 32] & 0xF0) != 0xC0:
            i += 1          # resync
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
