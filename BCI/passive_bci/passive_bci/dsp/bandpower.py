"""슬라이딩 윈도우 밴드파워 (Welch, 아티팩트 구간 제외) + 채널 품질.

창(기본 2초)을 1초 세그먼트(50% 겹침)로 나눠 주기도표를 평균한다.
artifact 채널(Fp1)의 피크-피크가 임계값을 넘는 세그먼트는 평균에서 뺀다 → 깜빡임이 창 안에 남아 있어도
세타/알파가 오염되지 않는다. 깨끗한 세그먼트가 하나도 없으면 None (그 갱신은 동결).
"""
from __future__ import annotations

import numpy as np
from scipy import signal

from ..types import BandPowers, ChannelQuality

BAND_NAMES = ("theta", "alpha", "low_beta")


def band_powers(x: np.ndarray, fs: float, bands: dict[str, list[float]], names: list[str],
                cols: list[int], t: float, artifact: np.ndarray | None = None,
                reject_ptp_uv: float = 0.0, state_max_ptp_uv: float = 0.0,
                emg: np.ndarray | None = None, emg_limit: np.ndarray | None = None) -> tuple[BandPowers | None, int, int]:
    """x: (n, 8) 필터된 창. cols/names = 상태 계산 채널. artifact: (n,) 게이팅 채널 (없으면 None).
    state_max_ptp_uv: 상태 채널 자체가 이 피크-피크를 넘는 세그먼트도 제외 (전극 움직임 · 접촉 불량).
    emg / emg_limit: 상태 채널의 30~95 Hz 신호 (n, len(cols)) / 채널별 RMS 한도 — 넘는 세그먼트 제외 (근육 잡음).
    반환: (BandPowers µV² 또는 None, 쓴 세그먼트 수, 전체 세그먼트 수)."""
    nper = int(min(len(x), fs))            # 1초 세그먼트 → 1 Hz 해상도
    if nper < 16 or not cols:
        return None, 0, 0
    hop = max(nper // 2, 1)
    starts = range(0, len(x) - nper + 1, hop)
    win = signal.get_window("hann", nper)
    scale = 1.0 / (fs * (win ** 2).sum())
    f = np.fft.rfftfreq(nper, 1.0 / fs)
    acc = None
    used = 0
    total = 0
    for s in starts:
        total += 1
        if artifact is not None and reject_ptp_uv > 0:
            a = artifact[s:s + nper]
            if a.max() - a.min() > reject_ptp_uv:
                continue
        seg = x[s:s + nper, cols]
        if state_max_ptp_uv > 0 and (seg.max(axis=0) - seg.min(axis=0)).max() > state_max_ptp_uv:
            continue
        if emg is not None and emg_limit is not None:
            if (np.sqrt(np.mean(emg[s:s + nper] ** 2, axis=0)) > emg_limit).any():
                continue
        seg = seg - seg.mean(axis=0)
        spec = np.abs(np.fft.rfft(seg * win[:, None], axis=0)) ** 2 * scale
        spec[1:-1] *= 2.0                   # 단측
        acc = spec if acc is None else acc + spec
        used += 1
    if used == 0:
        return None, 0, total
    pxx = acc / used
    df = f[1] - f[0]
    out = {b: {} for b in BAND_NAMES}
    for b in BAND_NAMES:
        lo, hi = bands[b]
        m = (f >= lo) & (f < hi)
        p = pxx[m].sum(axis=0) * df
        for i, nm in enumerate(names):
            out[b][nm] = float(p[i])
    return BandPowers(t=t, **out), used, total


def channel_quality(raw: np.ndarray, filt: np.ndarray, channels: list[dict], railed_uv: float,
                    railed_pct: float, flat_std_uv: float, noisy_rms_uv: float = 0.0) -> dict[str, ChannelQuality]:
    """채널 이름 → 품질 (ok / railed / flat / noisy / off). raw/filt: (n, 8) 같은 창.
    noisy = 필터 후 RMS가 noisy_rms_uv 초과 (정상 EEG 1~30 Hz는 보통 10~30 µV)."""
    q: dict[str, ChannelQuality] = {}
    for c in channels:
        col = c["index"] - 1
        if not c.get("enabled"):
            q[c["name"]] = ChannelQuality("off", 0.0, 0.0)
            continue
        if len(raw) == 0:
            q[c["name"]] = ChannelQuality("flat", 0.0, 0.0)
            continue
        rp = float((np.abs(raw[:, col]) >= railed_uv).mean() * 100.0)
        rms = float(np.sqrt(np.mean(filt[:, col] ** 2))) if len(filt) else 0.0
        std = float(filt[:, col].std()) if len(filt) else 0.0
        if rp >= railed_pct:
            status = "railed"
        elif std < flat_std_uv:
            status = "flat"
        elif noisy_rms_uv > 0 and rms > noisy_rms_uv and c.get("role") != "artifact":
            status = "noisy"
        else:
            status = "ok"
        q[c["name"]] = ChannelQuality(status, rp, rms)
    return q
