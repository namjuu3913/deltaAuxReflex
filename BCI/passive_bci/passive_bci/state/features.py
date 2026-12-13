"""밴드파워 → 상태 특징 (자연로그 파워). 채널은 번호가 아니라 config의 role로 찾는다.

  low_beta    : 전두 좌우(F3, F4) ln 로우베타 평균              → 긴장 · 패닉
  beta_alpha  : 전두 좌우 ln(로우베타 / 알파)                    → 각성
  withdrawal  : ln α_왼 − ln α_오른 (오른쪽 알파↓ = 오른쪽 활성↑) → 위축 · 부정 정서 (전두 알파 비대칭의 반대 부호)
  alpha       : 전두 좌우 ln 알파 평균                            → 이완 · 방심
  theta_mid   : 전두 중앙(Fz) ln 세타                             → 인지 부하
  theta_alpha : 전두 중앙 ln(세타 / 알파)                         → 인지 부하
역할 채널이 없으면 대체(예: Fz 없으면 좌우 평균) 또는 그 특징을 뺀다 → 가중치는 있는 것끼리 다시 정규화.
나중에 8채널(정수리 · 뒤통수)이 켜지면 여기에 역할별 특징을 추가하면 된다.
"""
from __future__ import annotations

import math

from ..config import Config
from ..types import BandPowers

EPS = 1e-6
FEATURE_NAMES = ("low_beta", "beta_alpha", "withdrawal", "alpha", "theta_mid", "theta_alpha")   # 기록 열 순서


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
