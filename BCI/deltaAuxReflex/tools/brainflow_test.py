"""ESP32 OpenBCI(Cyton WiFi) 에뮬레이터 BrainFlow 접속 테스트.

설치:   pip install brainflow numpy
사용법: python tools/brainflow_test.py <ESP32 IP> [초]
예:     python tools/brainflow_test.py 192.168.x.y 10   (or set BCI_DEVICE_IP)

1초마다 수신 샘플 수와 ch1~ch8 평균/표준편차(uV)를 출력한다.
"""
import os
import sys
import time

import numpy as np
from brainflow.board_shim import BoardIds, BoardShim, BrainFlowInputParams

ip = sys.argv[1] if len(sys.argv) > 1 else os.environ.get("BCI_DEVICE_IP", "")
if not ip:
    sys.exit("usage: brainflow_test.py <ESP32 IP> [seconds]   (or set BCI_DEVICE_IP)")
seconds = int(sys.argv[2]) if len(sys.argv) > 2 else 10

params = BrainFlowInputParams()
params.ip_address = ip
params.ip_port = 6677      # PC에서 열 TCP 포트 (ESP32가 여기로 접속)
params.timeout = 15

board_id = BoardIds.CYTON_WIFI_BOARD.value
BoardShim.enable_board_logger()
board = BoardShim(board_id, params)
eeg_ch = BoardShim.get_eeg_channels(board_id)
fs = BoardShim.get_sampling_rate(board_id)

board.prepare_session()          # GET /board, POST /tcp, ~4, d
print(board.config_board("~~"))  # 샘플레이트 조회
board.start_stream()
print(f"streaming... (BrainFlow fs={fs}Hz)")

try:
    for _ in range(seconds):
        time.sleep(1)
        data = board.get_board_data()
        n = data.shape[1]
        if n == 0:
            print("0 samples")
            continue
        eeg = data[eeg_ch]
        stats = "  ".join(f"{m:7.1f}±{s:5.1f}" for m, s in zip(eeg.mean(1), eeg.std(1)))
        print(f"{n:5d} samples | {stats}")
finally:
    board.stop_stream()
    board.release_session()
