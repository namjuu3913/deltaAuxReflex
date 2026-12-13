"""State estimation — panic / relax (inattention) / load (cognitive load) 0..1, game-compatible label, AI override basis.

  score = sigmoid(gain × (Σ wᵢ·zᵢ / Σ|wᵢ| − offset))   z = z score vs. baseline (available features only)
  At baseline (z≈0) with offset 1, gain 1.5 → about 0.18. Mean z +1 → 0.5, +2 → 0.82
  Scores are frozen while a gate (blink etc.) blocks (the EMA stops too).

Override basis: eligible only when panic stays at or above panic_threshold for longer than min_hold_s,
  calibration is done and signal quality is fine. reason is one line of English → quoted as-is in game logs and NIL/LLM text.
"""
from __future__ import annotations

import math

from ..config import Config
from ..types import GateStatus, OverrideBasis, StateEstimate

SIGNED = {"low_beta_neg": ("low_beta", -1.0)}   # weight name → (feature, sign)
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
        self._confirmed_t = -1e9     # last time an override basis was confirmed (latch)
        self._confirmed_reason = ""
        self.panic_fast: float | None = None
        self._cand = "CALM"          # pending label (must hold for label_min_hold_s to be committed)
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
            if new["panic"] is not None:   # fast smoothing for soft intervention (no hold condition → about 1 s delay)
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
            # switch labels only after staying on that side for min_hold_s (so normal swings do not flicker PANIC —
            # in game PANIC = thrust ×2.5). The same rule applies when returning to CALM.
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
        if muscle_s < clear:   # frowning / forehead tension → beta may be raised by muscle
            problems.append(f"muscle artifact (EMG) {muscle_s:.1f} s ago, needs {clear:.0f} s clear")
        if gate.blocked:
            pass                                    # frozen: keep the timer (a single blink does not erase the basis)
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
        # latch: a confirmed basis is held for latch_s (so it is still alive when needed even if the state judgment lags a few seconds).
        # losing calibration also releases the latch.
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
