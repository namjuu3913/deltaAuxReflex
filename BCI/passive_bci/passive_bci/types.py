"""Data structures passed between modules."""
from __future__ import annotations

from dataclasses import asdict, dataclass, field

import numpy as np

N_CHANNELS = 8   # board layout (ADS1299, 8 channels) — which are active is in config.channels


@dataclass
class EEGChunk:
    """ingest → dsp. A chunk of new samples (keeps the 8-channel layout)."""
    t: np.ndarray            # (n,) Unix time (s)
    data: np.ndarray         # (n, 8) µV, raw signal (before filtering)
    fs: float

    def __len__(self) -> int:
        return len(self.t)


@dataclass
class BandPowers:
    """dsp → state. Active channel name → band power (µV²)."""
    t: float
    theta: dict[str, float]
    alpha: dict[str, float]
    low_beta: dict[str, float]

    def band(self, name: str) -> dict[str, float]:
        return getattr(self, name)


@dataclass
class ChannelQuality:
    status: str              # ok / railed / flat / off
    railed_pct: float
    rms_uv: float            # after filtering


@dataclass
class GateStatus:
    blocked: bool
    reasons: list[str] = field(default_factory=list)


@dataclass
class OverrideBasis:
    """Basis for forced AI intervention (override) — so the game and NIL can quote it as-is."""
    eligible: bool           # there is a physiological basis for intervening
    level: float             # panic score (0..1)
    held_s: float            # how long it has stayed above the threshold
    reason: str              # human-readable basis (English — goes straight into NIL/LLM text)
    latched: bool = False    # condition no longer met, but a recently confirmed basis is being held (state.override.latch_s)
    latch_left_s: float = 0.0


@dataclass
class StateEstimate:
    """state → output / GUI / recording."""
    t: float
    seq: int
    panic: float
    relax: float
    load: float
    label: str               # CALM / FOCUS / PANIC (compatible with the game's Bio-FSM)
    gated: bool
    gate_reasons: list[str]
    calibrated: bool
    quality: dict[str, str]
    override: OverrideBasis
    z: dict[str, float] = field(default_factory=dict)       # z per feature (debug · recording)
    emg: float = 0.0         # muscle noise level (max RMS / threshold, 1 or more = muscle noise)
    readiness: float = 0.0   # fast indicator for soft intervention (0..1) — fast-smoothed panic, no hold condition (state.soft)
    panic_fast: float = 0.0
    bands: dict[str, dict[str, float]] | None = None

    def to_json_dict(self, include_bands: bool = False) -> dict:
        d = {
            "v": 1, "t": round(self.t, 4), "seq": self.seq,
            "panic": round(self.panic, 3), "relax": round(self.relax, 3), "load": round(self.load, 3),
            "label": self.label, "gated": self.gated, "gate_reasons": self.gate_reasons,
            "calibrated": self.calibrated, "quality": self.quality, "emg": round(self.emg, 2),
            "override": asdict(self.override),
            "soft": {"readiness": round(self.readiness, 3), "panic_fast": round(self.panic_fast, 3)},
        }
        d["override"]["latch_left_s"] = round(d["override"]["latch_left_s"], 2)
        d["override"]["level"] = round(d["override"]["level"], 3)
        d["override"]["held_s"] = round(d["override"]["held_s"], 2)
        if include_bands and self.bands:
            d["bands"] = {b: {k: round(v, 3) for k, v in ch.items()} for b, ch in self.bands.items()}
        return d
