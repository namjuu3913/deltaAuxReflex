"""EEG input abstract interface — real board / mock / file replay / raw packets are handled the same way."""
from __future__ import annotations

from abc import ABC, abstractmethod

from ..config import Config
from ..types import EEGChunk


class EEGSource(ABC):
    name = "base"

    def __init__(self, cfg: Config):
        self.cfg = cfg
        self.fs: float = float(cfg.get("source.fs", 250))

    @abstractmethod
    def start(self) -> None: ...

    @abstractmethod
    def read(self) -> EEGChunk | None:
        """Samples received since the last call (None if none). Non-blocking."""

    @abstractmethod
    def stop(self) -> None: ...

    def send_command(self, cmd: str) -> str:
        """Board command (e.g. ~6). Ignored by sources that do not support it."""
        return ""


def make_source(cfg: Config, kind: str | None = None) -> EEGSource:
    kind = kind or cfg.get("source.type", "mock")
    if kind == "mock":
        from .mock import MockSource
        return MockSource(cfg)
    if kind == "cyton_wifi":
        from .cyton_wifi import CytonWifiSource
        return CytonWifiSource(cfg)
    if kind == "replay":
        from .replay import ReplaySource
        return ReplaySource(cfg)
    if kind == "raw_udp":
        from .raw_packet import RawUdpSource
        return RawUdpSource(cfg)
    raise ValueError(f"unknown source.type: {kind}")
