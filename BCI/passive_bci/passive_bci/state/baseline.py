"""Per-person baseline — mean and std per feature.

Calibration: collects features over N seconds of sitting comfortably (excluding gated moments) and saves them → calibrated = True.
Before calibration: a provisional baseline from the last auto_baseline_s (calibrated = False → never used as an override basis).
"""
from __future__ import annotations

import json
import time
from collections import deque
from pathlib import Path

import numpy as np


class Baseline:
    def __init__(self, min_std: float = 0.05, prior_std: float = 0.4, prior_weight_s: float = 20.0,
                 hop_s: float = 0.1):
        self.min_std = min_std
        # a short calibration (10 s) sees only a few cycles of slow band power drift and underestimates the std
        # → normal variation looks like a 2–3σ "panic". Blend the measurement with a typical EEG ln-power std (prior_std)
        #   weighted as prior_weight_s seconds of data (Bayesian shrinkage).
        self.prior_std = prior_std
        self.prior_weight_s = prior_weight_s
        self.hop_s = hop_s
        self.stats: dict[str, tuple[float, float]] = {}
        self.calibrated = False
        self.meta: dict = {}
        self._auto: deque = deque()
        self._collect: list[dict[str, float]] | None = None
        self._collect_until = 0.0
        self._collect_seconds = 0.0
        self._collect_total = 0
        self.last_result = ""                 # last calibration result (human-readable)

    # ─── z scores ───
    def z(self, feats: dict[str, float], clip: float) -> dict[str, float]:
        out = {}
        for k, v in feats.items():
            if k in self.stats:
                m, s = self.stats[k]
                out[k] = float(np.clip((v - m) / s, -clip, clip))
        return out

    # ─── Provisional baseline (before calibration) ───
    def feed_auto(self, t: float, feats: dict[str, float], horizon_s: float) -> None:
        self._auto.append((t, feats))
        while self._auto and t - self._auto[0][0] > horizon_s:
            self._auto.popleft()
        if not self.calibrated and len(self._auto) >= 20:
            self.stats = self._compute([f for _, f in self._auto], t - self._auto[0][0])

    # ─── Calibration ───
    def start_calibration(self, t: float, seconds: float) -> None:
        self._collect = []
        self._collect_total = 0
        self._collect_until = t + seconds
        self._collect_seconds = seconds

    @property
    def collecting(self) -> bool:
        return self._collect is not None

    def calibration_progress(self, t: float) -> float:
        if self._collect is None or self._collect_seconds <= 0:
            return 0.0
        return float(np.clip(1.0 - (self._collect_until - t) / self._collect_seconds, 0.0, 1.0))

    def feed_calibration(self, t: float, feats: dict[str, float], clean: bool = True,
                         min_clean_frac: float = 0.5) -> str:
        """Collects clean updates only. Returns: "" (in progress) / "done" / "rejected" (too few clean updates → keep the old baseline)."""
        if self._collect is None:
            return ""
        self._collect_total += 1
        if clean and feats:
            self._collect.append(feats)
        if t < self._collect_until:
            return ""
        frames = self._collect
        self._collect = None
        frac = len(frames) / max(self._collect_total, 1)
        if len(frames) < 10 or frac < min_clean_frac:
            self.last_result = (f"calibration REJECTED: only {len(frames)}/{self._collect_total} clean updates "
                                f"({frac * 100:.0f}% < {min_clean_frac * 100:.0f}%) — check electrode contact and retry")
            return "rejected"
        self.stats = self._compute(frames, self._collect_seconds * len(frames) / max(self._collect_total, 1))
        self.calibrated = True
        self.meta = {"created": time.strftime("%Y-%m-%d %H:%M:%S"), "seconds": self._collect_seconds,
                     "frames": len(frames), "clean_frac": round(frac, 2)}
        self.last_result = f"calibration done: {len(frames)}/{self._collect_total} clean updates ({frac * 100:.0f}%)"
        return "done"

    def _compute(self, frames: list[dict[str, float]], seconds: float = 0.0) -> dict[str, tuple[float, float]]:
        keys = set().union(*frames) if frames else set()
        out = {}
        for k in keys:
            v = np.array([f[k] for f in frames if k in f])
            if len(v):
                n = max(seconds, len(v) * self.hop_s)       # clean time measured (s)
                n0 = self.prior_weight_s
                sd = float(np.sqrt((n * v.std() ** 2 + n0 * self.prior_std ** 2) / (n + n0))) if n0 > 0 else float(v.std())
                out[k] = (float(np.median(v)), max(sd, self.min_std))
        return out

    # ─── File ───
    def save(self, path: Path, channels: list[dict]) -> None:
        path.write_text(json.dumps({
            **self.meta,
            "channels": [{k: c[k] for k in ("index", "name", "role")} for c in channels if c.get("enabled")],
            "features": {k: {"mean": round(m, 5), "std": round(s, 5)} for k, (m, s) in sorted(self.stats.items())},
        }, indent=2), encoding="utf-8")

    def load(self, path: Path, channels: list[dict]) -> bool:
        """Loads only when the channel layout matches (recalibrate when the electrode layout changes)."""
        try:
            d = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return False
        now = [{k: c[k] for k in ("index", "name", "role")} for c in channels if c.get("enabled")]
        if d.get("channels") != now:
            return False
        self.stats = {k: (v["mean"], v["std"]) for k, v in d.get("features", {}).items()}
        self.meta = {k: d[k] for k in ("created", "seconds", "frames") if k in d}
        self.calibrated = bool(self.stats)
        return self.calibrated
