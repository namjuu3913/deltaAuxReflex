"""OpenBCI → deltaAuxReflex bridge (BrainFlow)

Reads EEG from an OpenBCI board and sends it to the game as the same 64-byte "EEG1" UDP packets the ESP32 firmware sends (250 Hz, 8 slots).
→ Real brainwaves can replace the synthetic signal while the game-side BCIReceiver (GDExtension C++) stays unchanged.

  python openbci_bridge.py --board synthetic                       # test without hardware (BrainFlow synthetic signal)
  python openbci_bridge.py --board cyton --serial-port COM3         # Cyton (8ch, 250 Hz) + USB dongle
  python openbci_bridge.py --board cyton --serial-port COM3 --calibrate 60   # 60 s resting baseline, then stream
  python openbci_bridge.py --board ganglion --serial-port COM4      # Ganglion (4ch, 200 Hz → 250 Hz interpolated)

──────────────── Game slots (electrode layout BCIReceiver expects) ────────────────
  Slots 0,1 : left frontal    (e.g. Fp1, F3)      → Arousal, Valence (left/right asymmetry)
  Slots 2,3 : right frontal   (e.g. Fp2, F4)
  Slots 4~7 : central motor cortex (e.g. C3, Cz, C4, Pz) → Dominance
  --channels sets the order "board channel number (1-based) → slots 0..7". Default: Cyton 1..8 as-is, Ganglion 1,1,2,2,3,4,3,4

──────────────── Calibration (important) ────────────────
The game's thresholds (beta RMS 40 µV = max, CALM ≈ 5 µV) were tuned against the ESP32 "synthetic" signal.
Real EEG beta is usually a few µV, so sent as-is it always reads CALM.
  --calibrate N : measures a baseline over the first N seconds while sitting relaxed (eyes open, jaw unclenched),
                  computes a per-channel gain so "baseline beta RMS → --target-rms (default 5 µV)", and saves it to calibration.json.
                  Relative to the game, FOCUS ≈ 2.8x and PANIC ≈ 5.6x the baseline beta power (RMS).
  Later runs use the saved calibration.json automatically (--no-calib means gain 1).
  ⚠ Muscle noise (jaw, eyebrows, blinks) leaks heavily into the beta band → the main cause of false PANIC.

──────────────── Packet ────────────────
  '<IIQ8fB15x' = magic 0x45454731, seq u32, timestamp_us u64 (board time, Unix µs), 8 × float (µV, DC removed, gain applied),
                 hw_state u8 (bit0 = panic button: none on OpenBCI → 0, bit1 = signal OK: no railed/flat channel among those in use)
  The 60 Hz notch and beta filter are done by the game (BCIReceiver). The bridge only removes DC (0.5 Hz high-pass) and applies gain.

Recording: --record saves raw signal + sent values to session_logs/openbci_<time>.csv (aligned to the game session log's "clock" event by the same Unix time).
"""
from __future__ import annotations

import argparse
import csv
import json
import socket
import struct
import sys
import time
from pathlib import Path

import numpy as np
from brainflow.board_shim import BoardIds, BoardShim, BrainFlowInputParams

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent.parent                       # repo root
FMT = "<IIQ8fB15x"
MAGIC = 0x45454731
GAME_RATE = 250
assert struct.calcsize(FMT) == 64

BOARDS = {
    "cyton": BoardIds.CYTON_BOARD,
    "cyton-daisy": BoardIds.CYTON_DAISY_BOARD,
    "ganglion": BoardIds.GANGLION_BOARD,
    "synthetic": BoardIds.SYNTHETIC_BOARD,
}
DEFAULT_CHANNELS = {
    "cyton": "1,2,3,4,5,6,7,8",
    "cyton-daisy": "1,2,3,4,5,6,7,8",
    "ganglion": "1,1,2,2,3,4,3,4",
    "synthetic": "1,2,3,4,5,6,7,8",
}
# Cyton (ADS1299, gain 24) rails at ≈ ±187,500 µV — a detached or poorly contacting electrode sticks near this value
RAILED_UV = 180_000.0


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="OpenBCI → deltaAuxReflex EEG1 UDP bridge")
    p.add_argument("--board", default="cyton", choices=list(BOARDS))
    p.add_argument("--serial-port", default="", help="COM port of the Cyton/Ganglion dongle (e.g. COM3)")
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--port", type=int, default=5005)
    p.add_argument("--channels", default="", help="8 comma-separated board channel numbers (1-based) for game slots 0..7")
    p.add_argument("--calibrate", type=float, default=0.0, help="resting baseline duration (s). 0 = use saved calibration")
    p.add_argument("--calib-file", default=str(HERE / "calibration.json"))
    p.add_argument("--no-calib", action="store_true", help="do not apply calibration gains (raw µV)")
    p.add_argument("--target-rms", type=float, default=5.0, help="gain so the baseline beta RMS becomes this value in µV (game CALM level)")
    p.add_argument("--record", action="store_true", help="record to session_logs/openbci_<time>.csv")
    p.add_argument("--status-every", type=float, default=2.0, help="signal status print interval (s)")
    p.add_argument("--duration", type=float, default=0.0, help="exit after this many seconds (0 = until Ctrl+C)")
    return p.parse_args()


# ─── Signal processing ───
class DCBlocker:
    """First-order high-pass (≈0.5 Hz): removes the electrode DC offset (tens of thousands of µV). Per sample, on a channel vector."""

    def __init__(self, n: int, rate: float, fc: float = 0.5):
        self.r = float(np.exp(-2.0 * np.pi * fc / rate))
        self.x1 = None
        self.y1 = np.zeros(n)

    def process(self, x: np.ndarray) -> np.ndarray:   # x: (samples, ch)
        out = np.empty_like(x)
        if self.x1 is None:
            self.x1 = x[0].copy()
            self.y1 = np.zeros(x.shape[1])
        for i in range(len(x)):
            y = x[i] - self.x1 + self.r * self.y1
            self.x1 = x[i]
            self.y1 = y
            out[i] = y
        return out


class Resampler:
    """Streaming linear interpolation: board sample rate → 250 Hz (passes through if equal)."""

    def __init__(self, in_rate: float, out_rate: float):
        self.step = in_rate / out_rate
        self.pos = 0.0
        self.prev = None

    def push(self, x: np.ndarray) -> np.ndarray:
        if abs(self.step - 1.0) < 1e-9 or len(x) == 0:
            return x
        data = x if self.prev is None else np.vstack([self.prev[None], x])
        out = []
        last = len(data) - 1
        while self.pos <= last:
            i = int(self.pos)
            f = self.pos - i
            out.append(data[i] if i >= last else data[i] * (1.0 - f) + data[i + 1] * f)
            self.pos += self.step
        self.pos -= last
        self.prev = data[-1]
        return np.array(out) if out else np.empty((0, x.shape[1]))


def band_rms(x: np.ndarray, rate: float, lo: float, hi: float) -> np.ndarray:
    """Per-channel band RMS (µV). x: (samples, ch), mean removed + Hann-window FFT."""
    if len(x) < 16:
        return np.zeros(x.shape[1])
    x = x - x.mean(axis=0)
    w = np.hanning(len(x))[:, None]
    spec = np.fft.rfft(x * w, axis=0)
    freqs = np.fft.rfftfreq(len(x), 1.0 / rate)
    band = (freqs >= lo) & (freqs <= hi)
    # Parseval: one-sided spectrum → mean power (window energy corrected)
    power = 2.0 * (np.abs(spec[band]) ** 2).sum(axis=0) / (w ** 2).sum() / len(x)
    return np.sqrt(power)


# ─── Calibration ───
def load_calibration(path: str, n: int) -> np.ndarray | None:
    try:
        d = json.loads(Path(path).read_text(encoding="utf-8"))
        g = np.array(d["gains"], dtype=float)
        return g if len(g) == n else None
    except (OSError, ValueError, KeyError):
        return None


def save_calibration(path: str, gains: np.ndarray, baseline: np.ndarray, args, seconds: float) -> None:
    Path(path).write_text(json.dumps({
        "board": args.board, "channels": args.channels, "seconds": seconds, "target_rms_uv": args.target_rms,
        "baseline_beta_rms_uv": [round(float(b), 3) for b in baseline],
        "gains": [round(float(g), 4) for g in gains],
        "created": time.strftime("%Y-%m-%d %H:%M:%S"),
    }, indent=2), encoding="utf-8")


# ─── Main ───
def main() -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")   # safe non-ASCII output to console and file
    args = parse_args()
    board_id = BOARDS[args.board]
    if not args.channels:
        args.channels = DEFAULT_CHANNELS[args.board]
    rate = BoardShim.get_sampling_rate(board_id)
    eeg_rows = BoardShim.get_eeg_channels(board_id)
    ts_row = BoardShim.get_timestamp_channel(board_id)
    sel = [int(c) for c in args.channels.split(",") if c.strip()]
    if len(sel) != 8 or not all(1 <= c <= len(eeg_rows) for c in sel):
        print(f"--channels must be 8 numbers in range 1..{len(eeg_rows)}: {args.channels}")
        return 2
    rows = [eeg_rows[c - 1] for c in sel]
    used = sorted(set(rows))

    params = BrainFlowInputParams()
    params.serial_port = args.serial_port
    BoardShim.disable_board_logger()
    board = BoardShim(board_id, params)
    print(f"[bridge] {args.board} {rate} Hz, board channels {sel} → game slots 0..7, UDP {args.host}:{args.port}")
    board.prepare_session()
    board.start_stream(45000)
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)

    gains = np.ones(8)
    if args.no_calib:
        print("[bridge] calibration off (gain 1)")
    elif args.calibrate <= 0:
        g = load_calibration(args.calib_file, 8)
        if g is None:
            print("[bridge] ⚠ no calibration file → gain 1. Real EEG may always read CALM in game (--calibrate 60 recommended)")
        else:
            gains = g
            print(f"[bridge] calibration applied {args.calib_file}: {np.round(gains, 2).tolist()}")

    dc = DCBlocker(len(rows), rate)
    rs = Resampler(rate, GAME_RATE)
    seq = 0
    hist = []            # recent samples (status / calibration), after DC removal / before gain
    raw_hist = []        # raw signal for railed detection
    calib_buf = []
    calib_until = time.time() + args.calibrate if args.calibrate > 0 else 0.0
    if calib_until:
        print(f"[bridge] calibrating {args.calibrate:.0f} s: sit comfortably and look at the screen (relax the jaw, blink normally)")
    rec = None
    if args.record:
        logdir = ROOT / "session_logs"
        logdir.mkdir(exist_ok=True)
        path = logdir / f"openbci_{time.strftime('%Y%m%d_%H%M%S')}.csv"
        rec_f = open(path, "w", newline="", encoding="utf-8")
        rec = csv.writer(rec_f)
        rec.writerow(["unix_time"] + [f"raw_ch{c}" for c in sel] + [f"slot{i}" for i in range(8)] + ["hw_state"])
        print(f"[bridge] recording → {path}")

    t_start = time.time()
    next_status = t_start + args.status_every
    sent = 0
    ok_flag = 0
    try:
        while True:
            data = board.get_board_data()           # (rows, samples) — everything new
            if data.shape[1] > 0:
                raw = data[rows].T                   # (samples, 8 slots)
                ts = data[ts_row]
                clean = dc.process(raw)
                hist.append(clean)
                raw_hist.append(raw)
                if calib_until:
                    calib_buf.append(clean)
                both = np.hstack([clean, ts[:, None]])
                out = rs.push(both)
                for i in range(len(out)):
                    vals = (out[i, :8] * gains).astype(np.float32)
                    sock.sendto(struct.pack(FMT, MAGIC, seq & 0xFFFFFFFF, int(out[i, 8] * 1e6), *vals, ok_flag),
                                (args.host, args.port))
                    seq += 1
                    sent += 1
                    if rec:
                        rec.writerow([f"{out[i, 8]:.6f}"] + [f"{v:.3f}" for v in out[i, :8]]
                                     + [f"{v:.3f}" for v in vals] + [ok_flag])
            now = time.time()
            if calib_until and now >= calib_until:
                buf = np.vstack(calib_buf) if calib_buf else np.empty((0, 8))
                # median of the beta RMS over 2 s windows → less sensitive to short muscle/blink noise
                win = int(rate * 2)
                vals = [band_rms(buf[k:k + win], rate, 13, 30) for k in range(0, len(buf) - win + 1, win)]
                if vals:
                    base = np.median(np.array(vals), axis=0)
                    gains = np.clip(args.target_rms / np.maximum(base, 1e-3), 0.1, 100.0)
                    save_calibration(args.calib_file, gains, base, args, args.calibrate)
                    print(f"[bridge] calibration done: baseline beta RMS {np.round(base, 2).tolist()} µV")
                    print(f"[bridge]                   gains {np.round(gains, 2).tolist()} → {args.calib_file}")
                    weak = [i for i in range(8) if base[i] < 0.3 or gains[i] >= 100.0]
                    if weak:
                        print(f"[bridge] ⚠ slots {weak}: baseline signal too weak (check electrode contact) — noise may be amplified a lot")
                else:
                    print("[bridge] ⚠ not enough calibration data — keeping gain 1")
                calib_until = 0.0
                calib_buf = []
            if now >= next_status and hist:
                win = np.vstack(hist)[-int(rate * args.status_every):]
                rwin = np.vstack(raw_hist)[-int(rate * args.status_every):]
                hist, raw_hist = [win], [rwin]
                beta = band_rms(win, rate, 13, 30)
                alpha = band_rms(win, rate, 8, 12)
                line = band_rms(win, rate, 58, 62) if rate > 130 else np.zeros(8)
                railed = (np.abs(rwin) > RAILED_UV).mean(axis=0)
                flat = win.std(axis=0) < 0.05
                bad = [i for i in range(8) if railed[i] > 0.05 or flat[i]]
                ok_flag = 0 if bad else 0x02
                # same formula as the game: mean frontal 4-channel beta power → RMS / 40 µV (approximate; the game's filter differs)
                est = float(np.sqrt(np.mean((beta[:4] * gains[:4]) ** 2)) / 40.0)
                print(f"[{now - t_start:6.1f}s] {sent / args.status_every:5.0f} pkt/s  "
                      f"beta {np.round(beta, 1).tolist()}  alpha {np.round(alpha, 1).tolist()}  "
                      f"60Hz {np.round(line, 1).tolist()}  arousal≈{min(est, 1.0):.2f}"
                      + (f"  ⚠ bad slots {bad} (railed/flat)" if bad else "  OK"))
                sent = 0
                next_status = now + args.status_every
            if args.duration and now - t_start >= args.duration:
                break
            time.sleep(0.005)
    except KeyboardInterrupt:
        pass
    finally:
        try:
            board.stop_stream()
            board.release_session()
        except Exception:
            pass
        if rec:
            rec_f.close()
        print("[bridge] stopped")
    return 0


if __name__ == "__main__":
    sys.exit(main())
