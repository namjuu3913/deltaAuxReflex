"""ESP32-S3 + ADS1299 (OpenBCI Cyton + WiFi Shield 에뮬레이터) — BrainFlow CYTON_WIFI_BOARD.

접속 순서 (BrainFlow가 처리): GET /board → POST /tcp (PC의 tcp_port) → ESP32가 PC로 TCP 접속 → 33바이트 패킷.
⚠ ESP32는 TCP 클라이언트를 하나만 받음 → 이 파이프라인을 돌릴 때는 OpenBCI GUI를 끌 것.
PC 방화벽이 tcp_port(기본 6677) 수신을 막으면 ESP32 시리얼에 "connect FAILED"가 찍힘.
"""
from __future__ import annotations

import numpy as np
from brainflow.board_shim import BoardIds, BoardShim, BrainFlowInputParams

from ..config import Config
from ..types import N_CHANNELS, EEGChunk
from .base import EEGSource


GAIN_CODE = {1: 0, 2: 1, 4: 2, 6: 3, 8: 4, 12: 5, 24: 6}


def channel_setting_commands(cfg: Config) -> list[str]:
    """OpenBCI 채널 설정 명령 'x(ch)(pwr)(gain)(input)(bias)(srb2)(srb1)X' — 8채널 모두.
    board.reference: SRB1 = 모든 채널 공통 기준(SRB1 On, SRB2 Off) / SRB2 = 채널별 SRB2 (OpenBCI 기본)."""
    gain = GAIN_CODE.get(int(cfg.get("board.pga_gain", 24)), 6)
    bias = 1 if cfg.get("board.bias", True) else 0
    srb1 = 1 if str(cfg.get("board.reference", "SRB1")).upper() == "SRB1" else 0
    srb2 = 1 - srb1
    return [f"x{ch}0{gain}0{bias}{srb2}{srb1}X" for ch in range(1, N_CHANNELS + 1)]


class CytonWifiSource(EEGSource):
    name = "cyton_wifi"

    def __init__(self, cfg: Config):
        super().__init__(cfg)
        self.board_id = BoardIds.CYTON_WIFI_BOARD.value
        self.board: BoardShim | None = None
        self.eeg_rows = BoardShim.get_eeg_channels(self.board_id)[:N_CHANNELS]
        self.ts_row = BoardShim.get_timestamp_channel(self.board_id)
        self.info = ""

    def start(self) -> None:
        p = BrainFlowInputParams()
        p.ip_address = str(self.cfg.get("source.ip"))
        p.ip_port = int(self.cfg.get("source.tcp_port", 6677))
        p.timeout = int(self.cfg.get("source.timeout_s", 15))
        BoardShim.disable_board_logger()
        self.board = BoardShim(self.board_id, p)
        self.board.prepare_session()
        cmd = self.cfg.get("source.sample_rate_cmd", "")
        if cmd:
            self.info = self.board.config_board(cmd)
        # BrainFlow 접속 과정의 'd'(기본값 복원)가 SRB2 기준으로 되돌리므로, config.board 설정을 다시 적용
        self.channel_replies = [self.board.config_board(c) for c in channel_setting_commands(self.cfg)]
        self.board.start_stream(45000)

    def read(self) -> EEGChunk | None:
        if self.board is None:
            return None
        d = self.board.get_board_data()
        if d.shape[1] == 0:
            return None
        return EEGChunk(t=d[self.ts_row].copy(), data=np.ascontiguousarray(d[self.eeg_rows].T), fs=self.fs)

    def stop(self) -> None:
        if self.board is not None:
            try:
                self.board.stop_stream()
            except Exception:
                pass
            try:
                self.board.release_session()
            except Exception:
                pass
            self.board = None

    def send_command(self, cmd: str) -> str:
        return self.board.config_board(cmd) if self.board else ""
