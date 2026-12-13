"""OpenBCI → deltaAuxReflex 브리지 (BrainFlow)

OpenBCI 보드의 EEG를 읽어, ESP32 펌웨어와 똑같은 64바이트 "EEG1" UDP 패킷(250 Hz, 8슬롯)으로 게임에 보낸다.
→ 게임 쪽 BCIReceiver(GDExtension C++)는 그대로 둔 채 실제 뇌파로 바꿀 수 있다.

  python openbci_bridge.py --board synthetic                       # 하드웨어 없이 시험 (BrainFlow 합성 신호)
  python openbci_bridge.py --board cyton --serial-port COM3         # Cyton (8ch, 250 Hz) + USB 동글
  python openbci_bridge.py --board cyton --serial-port COM3 --calibrate 60   # 60초 안정 기준 측정 후 스트리밍
  python openbci_bridge.py --board ganglion --serial-port COM4      # Ganglion (4ch, 200 Hz → 250 Hz 보간)

──────────────── 게임 슬롯 (BCIReceiver가 기대하는 전극 배치) ────────────────
  슬롯 0,1 : 왼쪽 전두엽   (예: Fp1, F3)      → Arousal, Valence(좌우 비대칭)
  슬롯 2,3 : 오른쪽 전두엽 (예: Fp2, F4)
  슬롯 4~7 : 정수리 운동피질 (예: C3, Cz, C4, Pz) → Dominance
  --channels 로 "보드 채널 번호(1부터) → 슬롯 0..7" 순서를 정한다. 기본: Cyton 1..8 그대로, Ganglion 1,1,2,2,3,4,3,4

──────────────── 보정 (중요) ────────────────
게임의 판정값(베타 RMS 40 µV = 최대, CALM ≈ 5 µV)은 ESP32 "합성" 신호에 맞춰져 있다.
실제 EEG의 베타 대역은 보통 수 µV라 그대로 보내면 항상 CALM이다.
  --calibrate N : 처음 N초 동안 편안히 앉아 있는(눈 뜨고, 이 악물지 않기) 기준을 재서
                  채널마다 "기준 베타 RMS → --target-rms(기본 5 µV)" 가 되는 배율을 계산, calibration.json에 저장.
                  게임 기준으로 FOCUS = 기준의 약 2.8배, PANIC = 약 5.6배 베타 파워(RMS)가 된다.
  이후 실행은 저장된 calibration.json을 자동으로 쓴다 (--no-calib 이면 배율 1).
  ⚠ 근육(턱 · 눈썹 · 눈 깜빡임) 잡음도 베타 대역에 크게 들어간다 → PANIC 오판의 주된 원인.

──────────────── 패킷 ────────────────
  '<IIQ8fB15x' = magic 0x45454731, seq u32, timestamp_us u64 (보드 시각, 유닉스 µs), 8 × float (µV, DC 제거 · 배율 적용),
                 hw_state u8 (bit0 = 패닉 버튼: OpenBCI엔 없음 → 0, bit1 = 신호 정상: 사용 채널 중 포화 · 평탄 없음)
  60 Hz 노치와 베타 필터는 게임(BCIReceiver)이 한다. 브리지는 DC 제거(0.5 Hz 고역통과)와 배율만.

기록: --record 이면 session_logs/openbci_<시각>.csv 에 원신호 + 보낸 값을 저장 (게임 세션 로그의 "clock" 이벤트 = 같은 유닉스 시각으로 맞춤).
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
# Cyton(ADS1299, 게인 24) 포화 ≈ ±187,500 µV — 전극이 떨어지거나 접촉 불량이면 이 근처에 붙음
RAILED_UV = 180_000.0


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="OpenBCI → deltaAuxReflex EEG1 UDP bridge")
    p.add_argument("--board", default="cyton", choices=list(BOARDS))
    p.add_argument("--serial-port", default="", help="Cyton/Ganglion 동글 COM 포트 (예: COM3)")
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--port", type=int, default=5005)
    p.add_argument("--channels", default="", help="게임 슬롯 0..7에 넣을 보드 채널 번호(1부터) 8개, 쉼표 구분")
    p.add_argument("--calibrate", type=float, default=0.0, help="안정 기준 측정 시간 (초). 0이면 저장된 보정 사용")
    p.add_argument("--calib-file", default=str(HERE / "calibration.json"))
    p.add_argument("--no-calib", action="store_true", help="보정 배율을 쓰지 않음 (원신호 µV 그대로)")
    p.add_argument("--target-rms", type=float, default=5.0, help="기준 베타 RMS가 이 값(µV)이 되도록 배율 (게임 CALM 수준)")
    p.add_argument("--record", action="store_true", help="session_logs/openbci_<시각>.csv 에 기록")
    p.add_argument("--status-every", type=float, default=2.0, help="신호 상태 출력 간격 (초)")
    p.add_argument("--duration", type=float, default=0.0, help="이 시간(초) 후 종료 (0 = Ctrl+C까지)")
    return p.parse_args()


# ─── 신호 처리 ───
class DCBlocker:
    """1차 고역통과 (≈0.5 Hz): 전극 DC 오프셋(수만 µV) 제거. 채널 벡터 단위로 샘플마다."""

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
    """스트리밍 선형 보간: 보드 샘플레이트 → 250 Hz (같으면 그대로 통과)."""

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
    """채널별 대역 RMS (µV). x: (samples, ch), 평균 제거 + 해닝 창 FFT."""
    if len(x) < 16:
        return np.zeros(x.shape[1])
    x = x - x.mean(axis=0)
    w = np.hanning(len(x))[:, None]
    spec = np.fft.rfft(x * w, axis=0)
    freqs = np.fft.rfftfreq(len(x), 1.0 / rate)
    band = (freqs >= lo) & (freqs <= hi)
    # 파스발: 단측 스펙트럼 → 평균 파워 (창 에너지 보정)
    power = 2.0 * (np.abs(spec[band]) ** 2).sum(axis=0) / (w ** 2).sum() / len(x)
    return np.sqrt(power)


# ─── 보정 ───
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


# ─── 메인 ───
def main() -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")   # 창 · 파일 출력 모두 한글 안전
    args = parse_args()
    board_id = BOARDS[args.board]
    if not args.channels:
        args.channels = DEFAULT_CHANNELS[args.board]
    rate = BoardShim.get_sampling_rate(board_id)
    eeg_rows = BoardShim.get_eeg_channels(board_id)
    ts_row = BoardShim.get_timestamp_channel(board_id)
    sel = [int(c) for c in args.channels.split(",") if c.strip()]
    if len(sel) != 8 or not all(1 <= c <= len(eeg_rows) for c in sel):
        print(f"--channels 는 1..{len(eeg_rows)} 범위 번호 8개여야 함: {args.channels}")
        return 2
    rows = [eeg_rows[c - 1] for c in sel]
    used = sorted(set(rows))

    params = BrainFlowInputParams()
    params.serial_port = args.serial_port
    BoardShim.disable_board_logger()
    board = BoardShim(board_id, params)
    print(f"[bridge] {args.board} {rate} Hz, 보드 채널 {sel} → 게임 슬롯 0..7, UDP {args.host}:{args.port}")
    board.prepare_session()
    board.start_stream(45000)
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)

    gains = np.ones(8)
    if args.no_calib:
        print("[bridge] 보정 끔 (배율 1)")
    elif args.calibrate <= 0:
        g = load_calibration(args.calib_file, 8)
        if g is None:
            print("[bridge] ⚠ 보정 파일 없음 → 배율 1. 실제 EEG는 게임에서 항상 CALM일 수 있음 (--calibrate 60 권장)")
        else:
            gains = g
            print(f"[bridge] 보정 적용 {args.calib_file}: {np.round(gains, 2).tolist()}")

    dc = DCBlocker(len(rows), rate)
    rs = Resampler(rate, GAME_RATE)
    seq = 0
    hist = []            # 최근 샘플 (상태 출력 · 보정용), DC 제거 후 / 배율 전
    raw_hist = []        # 포화 판정용 원신호
    calib_buf = []
    calib_until = time.time() + args.calibrate if args.calibrate > 0 else 0.0
    if calib_until:
        print(f"[bridge] 보정 {args.calibrate:.0f}초: 편하게 앉아 화면을 보세요 (턱 힘 빼기, 깜빡임 평소처럼)")
    rec = None
    if args.record:
        logdir = ROOT / "session_logs"
        logdir.mkdir(exist_ok=True)
        path = logdir / f"openbci_{time.strftime('%Y%m%d_%H%M%S')}.csv"
        rec_f = open(path, "w", newline="", encoding="utf-8")
        rec = csv.writer(rec_f)
        rec.writerow(["unix_time"] + [f"raw_ch{c}" for c in sel] + [f"slot{i}" for i in range(8)] + ["hw_state"])
        print(f"[bridge] 기록 → {path}")

    t_start = time.time()
    next_status = t_start + args.status_every
    sent = 0
    ok_flag = 0
    try:
        while True:
            data = board.get_board_data()           # (행, 샘플) — 새로 들어온 것 전부
            if data.shape[1] > 0:
                raw = data[rows].T                   # (샘플, 8 슬롯)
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
                # 2초 창별 베타 RMS의 중앙값 → 짧은 근육 · 깜빡임 잡음에 덜 흔들림
                win = int(rate * 2)
                vals = [band_rms(buf[k:k + win], rate, 13, 30) for k in range(0, len(buf) - win + 1, win)]
                if vals:
                    base = np.median(np.array(vals), axis=0)
                    gains = np.clip(args.target_rms / np.maximum(base, 1e-3), 0.1, 100.0)
                    save_calibration(args.calib_file, gains, base, args, args.calibrate)
                    print(f"[bridge] 보정 완료: 기준 베타 RMS {np.round(base, 2).tolist()} µV")
                    print(f"[bridge]            배율 {np.round(gains, 2).tolist()} → {args.calib_file}")
                    weak = [i for i in range(8) if base[i] < 0.3 or gains[i] >= 100.0]
                    if weak:
                        print(f"[bridge] ⚠ 슬롯 {weak}: 기준 신호가 너무 약함 (전극 접촉 확인) — 잡음이 크게 증폭될 수 있음")
                else:
                    print("[bridge] ⚠ 보정 데이터 부족 — 배율 1 유지")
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
                # 게임과 같은 식: 전두엽 4채널 베타 파워 평균 → RMS / 40 µV (게임 필터와 달라 대략값)
                est = float(np.sqrt(np.mean((beta[:4] * gains[:4]) ** 2)) / 40.0)
                print(f"[{now - t_start:6.1f}s] {sent / args.status_every:5.0f} pkt/s  "
                      f"beta {np.round(beta, 1).tolist()}  alpha {np.round(alpha, 1).tolist()}  "
                      f"60Hz {np.round(line, 1).tolist()}  arousal≈{min(est, 1.0):.2f}"
                      + (f"  ⚠ 불량 슬롯 {bad} (포화/평탄)" if bad else "  OK"))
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
        print("[bridge] 종료")
    return 0


if __name__ == "__main__":
    sys.exit(main())
