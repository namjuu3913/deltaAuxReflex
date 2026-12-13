"""Sliding-window band power (Welch, artifact segments excluded) + channel quality.

The window (default 2 s) is split into 1 s segments (50% overlap) and the periodograms are averaged.
Segments where the artifact channel (Fp1) peak-to-peak exceeds the threshold are left out → even with a blink inside the window,
theta/alpha are not contaminated. If no clean segment remains, returns None (that update is frozen).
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
    """x: (n, 8) filtered window. cols/names = state channels. artifact: (n,) gating channel (None if absent).
    state_max_ptp_uv: also excludes segments where a state channel itself exceeds this peak-to-peak (electrode motion, poor contact).
    emg / emg_limit: 30–95 Hz signal of the state channels (n, len(cols)) / per-channel RMS limit — segments above it are excluded (muscle noise).
    Returns: (BandPowers in µV² or None, segments used, total segments)."""
    nper = int(min(len(x), fs))            # 1 s segments → 1 Hz resolution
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
        spec[1:-1] *= 2.0                   # one-sided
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
    """Channel name → quality (ok / railed / flat / noisy / off). raw/filt: (n, 8), same window.
    noisy = filtered RMS above noisy_rms_uv (normal 1–30 Hz EEG is usually 10–30 µV)."""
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
