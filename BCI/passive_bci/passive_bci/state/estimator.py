"""상태 추정 — panic / relax(방심) / load(인지 부하) 0..1, 게임 호환 라벨, AI 오버라이드 근거.

  점수 = sigmoid(gain × (Σ wᵢ·zᵢ / Σ|wᵢ| − offset))   z = 기준 대비 z 점수 (있는 특징만)
  기준 상태(z≈0)에서 offset 1, gain 1.5 → 약 0.18. z가 평균 +1 → 0.5, +2 → 0.82
  게이트(깜빡임 등)에 막힌 동안은 점수를 동결 (EMA도 멈춤).

오버라이드 근거 (override): panic이 panic_threshold 이상으로 min_hold_s 넘게 계속되고,
  캘리브레이션 완료 · 신호 품질 정상일 때만 eligible. reason은 영어 한 줄 → 게임 로그 · NIL/LLM 문장에 그대로 인용.
"""
from __future__ import annotations

import math

from ..config import Config
from ..types import GateStatus, OverrideBasis, StateEstimate

SIGNED = {"low_beta_neg": ("low_beta", -1.0)}   # 가중치 이름 → (특징, 부호)
STATE_ROLES = ("frontal_left", "frontal_right", "frontal_mid")


def _sigmoid(x: float) -> float:
    return 1.0 / (1.0 + math.exp(-x))


class StateEstimator:
    def __init__(self, cfg: Config):
        self.cfg = cfg
        self.seq = 0
        self.scores: dict[str, float] | None = None
        self.label = "CALM"
        self.held_s = 0.0
        self._confirmed_t = -1e9     # 오버라이드 근거가 마지막으로 확인된 시각 (래치)
        self._confirmed_reason = ""
        self.panic_fast: float | None = None
        self._cand = "CALM"          # 바뀌려는 라벨 (label_min_hold_s 동안 유지돼야 확정)
        self._cand_s = 0.0
        self._last_t: float | None = None

    def _score(self, name: str, z: dict[str, float]) -> float | None:
        c = self.cfg.get(f"state.{name}", {})
        acc, wsum = 0.0, 0.0
        for wname, w in c.get("weights", {}).items():
            feat, sign = SIGNED.get(wname, (wname, 1.0))
            if feat in z:
                acc += float(w) * sign * z[feat]
                wsum += abs(float(w))
        if wsum == 0:
            return None
        return _sigmoid(float(c.get("gain", 1.5)) * (acc / wsum - float(c.get("offset", 1.0))))

    def _label(self, panic: float, load: float) -> str:
        L = self.cfg.get("state.labels", {})
        if self.label == "PANIC":
            if panic >= L.get("panic_off", 0.55):
                return "PANIC"
        elif panic >= L.get("panic_on", 0.7):
            return "PANIC"
        if self.label == "FOCUS":
            return "FOCUS" if load >= L.get("focus_off", 0.45) else "CALM"
        return "FOCUS" if load >= L.get("focus_on", 0.6) else "CALM"

    def update(self, t: float, z: dict[str, float], gate: GateStatus, calibrated: bool,
               quality: dict[str, str], muscle_s: float = 1e9, emg_level: float = 0.0) -> StateEstimate:
        dt = 0.0 if self._last_t is None else max(t - self._last_t, 0.0)
        self._last_t = t
        self.seq += 1
        if not gate.blocked or self.scores is None:
            new = {k: self._score(k, z) for k in ("panic", "relax", "load")}
            if new["panic"] is not None:   # 약한 개입용 빠른 평활 (유지 조건 없음 → 약 1초 지연)
                af = float(self.cfg.get("state.soft.ema_alpha", 0.5))
                self.panic_fast = new["panic"] if self.panic_fast is None else self.panic_fast + af * (new["panic"] - self.panic_fast)
            a = float(self.cfg.get("state.ema_alpha", 0.2))
            if self.scores is None:
                self.scores = {k: (v if v is not None else 0.0) for k, v in new.items()}
            else:
                for k, v in new.items():
                    if v is not None:
                        self.scores[k] += a * (v - self.scores[k])
            want = self._label(self.scores["panic"], self.scores["load"])
            # 라벨 전환은 min_hold_s 동안 계속 그 쪽일 때만 (평소 출렁임으로 PANIC이 깜빡이지 않게 —
            # 게임에서 PANIC = 추력 ×2.5). CALM으로 돌아가는 쪽도 같은 규칙.
            if want == self.label:
                self._cand, self._cand_s = want, 0.0
            elif want == self._cand:
                self._cand_s += dt
                if self._cand_s >= float(self.cfg.get("state.labels.min_hold_s", 1.0)):
                    self.label = want
                    self._cand_s = 0.0
            else:
                self._cand, self._cand_s = want, 0.0
        s = self.scores
        ov, problems = self._override(t, dt, s["panic"], gate, calibrated, quality, muscle_s)
        pf = self.panic_fast if self.panic_fast is not None else 0.0
        sc = self.cfg.get("state.soft", {})
        lo, hi = float(sc.get("start", 0.4)), float(sc.get("full", 0.7))
        ready = 0.0 if problems or not sc.get("enabled", True) else min(max((pf - lo) / max(hi - lo, 1e-3), 0.0), 1.0)
        return StateEstimate(
            t=t, seq=self.seq, panic=s["panic"], relax=s["relax"], load=s["load"], label=self.label,
            gated=gate.blocked, gate_reasons=gate.reasons, calibrated=calibrated, quality=quality,
            override=ov, z=z, emg=emg_level, readiness=ready, panic_fast=pf)

    def _override(self, t: float, dt: float, panic: float, gate: GateStatus, calibrated: bool,
                  quality: dict[str, str], muscle_s: float = 1e9) -> tuple[OverrideBasis, list[str]]:
        o = self.cfg.get("state.override", {})
        thr = float(o.get("panic_threshold", 0.7))
        need = float(o.get("min_hold_s", 1.5))
        state_chs = {c["name"] for r in STATE_ROLES for c in self.cfg.channel_by_role(r)}
        bad = [f"{n} {q}" for n, q in quality.items() if n in state_chs and q != "ok"]
        problems = []
        if o.get("require_calibrated", True) and not calibrated:
            problems.append("no calibrated baseline")
        if o.get("require_quality", True) and bad:
            problems.append("signal " + ", ".join(bad))
        clear = float(o.get("emg_clear_s", 3.0))
        if muscle_s < clear:   # 찡그림 · 이마 힘 → 베타가 근육 때문에 올랐을 수 있음
            problems.append(f"muscle artifact (EMG) {muscle_s:.1f} s ago, needs {clear:.0f} s clear")
        if gate.blocked:
            pass                                    # 동결: 타이머 유지 (깜빡임 한 번에 근거가 사라지지 않게)
        elif panic >= thr and not problems:
            self.held_s += dt
        else:
            self.held_s = 0.0
        eligible = not problems and self.held_s >= need
        if problems:
            reason = f"EEG not usable for override: {'; '.join(problems)} (panic {panic:.2f})"
        elif eligible:
            reason = f"pilot EEG panic {panic:.2f} above {thr:.2f} for {self.held_s:.1f} s (calibrated, signal ok)"
        elif panic >= thr:
            reason = f"pilot EEG panic {panic:.2f} above {thr:.2f} for {self.held_s:.1f} s, needs {need:.1f} s"
        else:
            reason = f"pilot EEG panic {panic:.2f} below {thr:.2f}"
        if gate.blocked:
            reason += f" [held: {', '.join(gate.reasons)}]"
        # 래치: 한 번 확인된 근거는 latch_s 동안 유지 (상태 판정이 몇 초 늦어도 필요한 순간에 근거가 살아 있게).
        # 캘리브레이션이 없어지면 래치도 해제.
        latch_s = float(o.get("latch_s", 5.0))
        latched = False
        left = 0.0
        if eligible:
            self._confirmed_t = t
            self._confirmed_reason = reason
        elif latch_s > 0 and t - self._confirmed_t < latch_s and (calibrated or not o.get("require_calibrated", True)):
            latched = True
            eligible = True
            left = latch_s - (t - self._confirmed_t)
            reason = f"latched {t - self._confirmed_t:.1f} s ago: {self._confirmed_reason} (now: {reason})"
        return OverrideBasis(eligible=eligible, level=panic, held_s=self.held_s, reason=reason,
                             latched=latched, latch_left_s=left), problems
