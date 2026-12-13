"""모듈 사이에 오가는 데이터 구조."""
from __future__ import annotations

from dataclasses import asdict, dataclass, field

import numpy as np

N_CHANNELS = 8   # 보드 구조 (ADS1299 8채널) — 활성 여부는 config.channels


@dataclass
class EEGChunk:
    """ingest → dsp. 새로 들어온 샘플 묶음 (8채널 구조 유지)."""
    t: np.ndarray            # (n,) 유닉스 시각 (초)
    data: np.ndarray         # (n, 8) µV, 원신호 (필터 전)
    fs: float

    def __len__(self) -> int:
        return len(self.t)


@dataclass
class BandPowers:
    """dsp → state. 활성 채널 이름 → 밴드 파워 (µV²)."""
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
    rms_uv: float            # 필터 후


@dataclass
class GateStatus:
    blocked: bool
    reasons: list[str] = field(default_factory=list)


@dataclass
class OverrideBasis:
    """AI 강제 개입(오버라이드)의 근거 — 게임과 NIL이 그대로 인용할 수 있게."""
    eligible: bool           # 개입해도 되는 생체 근거가 있음
    level: float             # panic 점수 (0..1)
    held_s: float            # 임계값 이상이 계속된 시간
    reason: str              # 사람이 읽는 근거 (영어 — NIL/LLM 문장에 그대로 넣음)
    latched: bool = False    # 지금은 조건이 아니지만 최근 확인된 근거를 유지 중 (state.override.latch_s)
    latch_left_s: float = 0.0


@dataclass
class StateEstimate:
    """state → output / GUI / 기록."""
    t: float
    seq: int
    panic: float
    relax: float
    load: float
    label: str               # CALM / FOCUS / PANIC (게임 Bio-FSM 호환)
    gated: bool
    gate_reasons: list[str]
    calibrated: bool
    quality: dict[str, str]
    override: OverrideBasis
    z: dict[str, float] = field(default_factory=dict)       # 특징별 z (디버그 · 기록)
    emg: float = 0.0         # 근육 잡음 수준 (최대 RMS / 임계값, 1 이상 = 근육 잡음)
    readiness: float = 0.0   # 약한 개입용 빠른 지표 (0..1) — 빠른 평활 panic, 유지 조건 없음 (state.soft)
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
