"""EEG 입력 추상 인터페이스 — 실제 보드 / mock / 파일 재생 / 원패킷을 같은 방식으로 다룬다."""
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
        """지난 호출 이후 새로 들어온 샘플 (없으면 None). 블로킹하지 않음."""

    @abstractmethod
    def stop(self) -> None: ...

    def send_command(self, cmd: str) -> str:
        """보드 명령 (예: ~6). 지원하지 않는 소스는 무시."""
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
    raise ValueError(f"알 수 없는 source.type: {kind}")
