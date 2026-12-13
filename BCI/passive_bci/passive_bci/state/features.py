"""Band power → state features (natural-log power). Channels are found by config role, not by number.

  low_beta    : mean ln low beta, frontal left/right (F3, F4)    → tension · panic
  beta_alpha  : frontal left/right ln(low beta / alpha)           → arousal
  withdrawal  : ln α_left − ln α_right (right alpha↓ = right activity↑) → withdrawal · negative affect (opposite sign of frontal alpha asymmetry)
  alpha       : mean ln alpha, frontal left/right                 → relaxation · inattention
  theta_mid   : ln theta, frontal midline (Fz)                    → cognitive load
  theta_alpha : frontal midline ln(theta / alpha)                 → cognitive load
If a role channel is missing, a substitute is used (e.g. left/right mean without Fz) or that feature is dropped → weights are renormalized over what remains.
When all 8 channels (parietal · occipital) are enabled later, add per-role features here.
"""
from __future__ import annotations

import math

from ..config import Config
from ..types import BandPowers

EPS = 1e-6
FEATURE_NAMES = ("low_beta", "beta_alpha", "withdrawal", "alpha", "theta_mid", "theta_alpha")   # recording column order


def _ln(p: float) -> float:
    return math.log(max(p, EPS))


def _mean(vals: list[float]) -> float | None:
    return sum(vals) / len(vals) if vals else None


def extract(bp: BandPowers, cfg: Config) -> dict[str, float]:
    names = lambda role: [c["name"] for c in cfg.channel_by_role(role)]
    left, right, mid = names("frontal_left"), names("frontal_right"), names("frontal_mid")
    lr = left + right

    def avg(band: str, chs: list[str]) -> float | None:
        d = bp.band(band)
        return _mean([_ln(d[n]) for n in chs if n in d])

    f: dict[str, float] = {}
    lb, al = avg("low_beta", lr), avg("alpha", lr)
    if lb is not None:
        f["low_beta"] = lb
    if al is not None:
        f["alpha"] = al
    if lb is not None and al is not None:
        f["beta_alpha"] = lb - al
    al_l, al_r = avg("alpha", left), avg("alpha", right)
    if al_l is not None and al_r is not None:
        f["withdrawal"] = al_l - al_r
    mid_chs = mid or lr
    th_m, al_m = avg("theta", mid_chs), avg("alpha", mid_chs)
    if th_m is not None:
        f["theta_mid"] = th_m
    if th_m is not None and al_m is not None:
        f["theta_alpha"] = th_m - al_m
    return f
