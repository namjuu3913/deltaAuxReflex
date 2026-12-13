"""BrainFlow connection test for the ESP32 OpenBCI (Cyton WiFi) emulator.

Install: pip install brainflow numpy
Usage:   python tools/brainflow_test.py <ESP32 IP> [seconds]
Example: python tools/brainflow_test.py 192.168.x.y 10   (or set BCI_DEVICE_IP)

Prints the number of received samples and the ch1-ch8 mean/std (uV) every second.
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
params.ip_port = 6677      # TCP port opened on the PC (the ESP32 connects to it)
params.timeout = 15

board_id = BoardIds.CYTON_WIFI_BOARD.value
BoardShim.enable_board_logger()
board = BoardShim(board_id, params)
eeg_ch = BoardShim.get_eeg_channels(board_id)
fs = BoardShim.get_sampling_rate(board_id)

board.prepare_session()          # GET /board, POST /tcp, ~4, d
print(board.config_board("~~"))  # query the sample rate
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
