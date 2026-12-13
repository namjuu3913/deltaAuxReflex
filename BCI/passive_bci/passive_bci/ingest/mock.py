"""가상 EEG — 하드웨어 없이 파이프라인 · GUI 시험용.

채널 역할(config.channels.role)에 맞춰 알파 · 세타 · 로우베타 성분을 만들고, 모드에 따라 진폭을 천천히 바꾼다.
  calm  : 기준 상태
  relax : 알파 ↑, 베타 ↓              (방심)
  focus : Fz 세타 ↑, 알파 ↓            (인지 부하)
  panic : 전두 로우베타 ↑ (오른쪽 더), 오른쪽 알파 ↓ (위축 비대칭)
  frown : 뇌파는 calm 그대로 + 찡그림 (1초 켜짐 / 2초 꺼짐 반복) — 넓은 대역 근육 잡음이 이마 채널에 섞임
artifact 채널(Fp1)에 깜빡임(큰 저주파 혹)을 넣고, 전두 채널에도 일부 번지게 한다.
send_command("mode panic") 처럼 실행 중 모드 변경. realtime=False면 호출마다 chunk_s만큼 즉시 생성(테스트용).
"""
from __future__ import annotations

import time

import numpy as np

from ..config import Config
from ..types import N_CHANNELS, EEGChunk
from .base import EEGSource

# 역할별 (alpha, theta, low_beta) 진폭 µV
MODES = {
    "calm":  {"frontal_left": (8, 4, 3),   "frontal_right": (8, 4, 3),    "frontal_mid": (7, 5, 3)},
    "relax": {"frontal_left": (14, 4, 2),  "frontal_right": (14, 4, 2),   "frontal_mid": (12, 5, 2)},
    "focus": {"frontal_left": (7, 5, 3),   "frontal_right": (7, 5, 3),    "frontal_mid": (5, 12, 3)},
    "panic": {"frontal_left": (6, 4, 8),   "frontal_right": (3.5, 4, 11), "frontal_mid": (5, 5, 7)},
}
MODES["frown"] = MODES["calm"]
EMG_UV = 25.0   # 찡그림 근육 잡음 RMS (µV, 넓은 대역)
DEFAULT_AMP = (5, 3, 2)


class MockSource(EEGSource):
    name = "mock"

    def __init__(self, cfg: Config, realtime: bool = True, chunk_s: float = 0.04, seed: int = 0):
        super().__init__(cfg)
        self.realtime = realtime
        self.chunk_s = chunk_s
        self.rng = np.random.default_rng(seed)
        self.mode = cfg.get("source.mock.mode", "calm")
        self._amp = np.zeros((N_CHANNELS, 3))
        self._phase = self.rng.uniform(0, 2 * np.pi, (N_CHANNELS, 4))
        self._dc = self.rng.uniform(-30000, 30000, N_CHANNELS)
        self._t = 0.0
        self._wall0 = 0.0
        self._sim_t0 = time.time()
        self._ou = np.zeros((N_CHANNELS, 3))     # 대역별 진폭의 느린 무작위 출렁임 (실제 EEG의 변동)
        self._blink_left = 0.0
        self._blink_n = 0
        self._target_amp(snap=True)

    def _roles(self) -> list[str]:
        roles = ["none"] * N_CHANNELS
        for c in self.cfg.channels():
            roles[c["index"] - 1] = c["role"]
        return roles

    def _target_amp(self, snap: bool = False) -> np.ndarray:
        table = MODES.get(self.mode, MODES["calm"])
        tgt = np.array([table.get(r, DEFAULT_AMP) for r in self._roles()], dtype=float)
        if snap:
            self._amp = tgt.copy()
        return tgt

    def start(self) -> None:
        self._wall0 = time.time()
        self._t = 0.0

    def stop(self) -> None:
        pass

    def send_command(self, cmd: str) -> str:
        parts = cmd.split()
        if len(parts) == 2 and parts[0] == "mode" and parts[1] in MODES:
            self.mode = parts[1]
            return f"mock mode {self.mode}"
        return ""

    def read(self) -> EEGChunk | None:
        if self.realtime:
            n = int((time.time() - self._wall0) * self.fs) - int(self._t * self.fs)
        else:
            n = int(round(self.chunk_s * self.fs))
        if n <= 0:
            return None
        fs = self.fs
        t = self._t + np.arange(n) / fs
        self._t += n / fs
        # 진폭: 목표로 시상수 1.5초
        k = 1.0 - np.exp(-(n / fs) / 1.5)
        self._amp += (self._target_amp() - self._amp) * k
        # 느린 출렁임: OU 과정 (시상수 2초) → 진폭 × exp(0.2·ou) ≈ 로그 파워 표준편차 0.4
        dt = n / fs
        self._ou += -self._ou * dt / 2.0 + np.sqrt(2 * dt / 2.0) * self.rng.normal(0, 1, self._ou.shape)
        var = np.exp(0.2 * self._ou)
        roles = self._roles()
        noise_uv = float(self.cfg.get("source.mock.noise_uv", 3.0))
        out = np.empty((n, N_CHANNELS))
        for ch in range(N_CHANNELS):
            a, th, b = self._amp[ch] * var[ch]
            # 진폭이 천천히 출렁이게 (실제 EEG처럼 버스트)
            mod = 1.0 + 0.3 * np.sin(2 * np.pi * 0.2 * t + self._phase[ch, 3])
            sig = (a * mod * np.sin(2 * np.pi * 10.0 * t + self._phase[ch, 0])
                   + th * np.sin(2 * np.pi * 6.0 * t + self._phase[ch, 1])
                   + b * np.sin(2 * np.pi * 16.0 * t + self._phase[ch, 2])
                   + 4.0 * np.sin(2 * np.pi * 60.0 * t)                       # 전원선
                   + self.rng.normal(0, noise_uv, n))
            out[:, ch] = self._dc[ch] + sig
        # 깜빡임: artifact 채널에 큰 혹 (0.3초, 200 µV), 전두에 일부
        rate = float(self.cfg.get("source.mock.blink_rate_hz", 0.25))
        blink = np.zeros(n)
        for i in range(n):
            if self._blink_left <= 0 and self.rng.random() < rate / fs:
                self._blink_left = 0.3
                self._blink_n += 1
            if self._blink_left > 0:
                ph = 1.0 - self._blink_left / 0.3
                blink[i] = 200.0 * np.sin(np.pi * ph) ** 2
                self._blink_left -= 1.0 / fs
        if self.mode == "frown":
            on = (np.fmod(t, 3.0) < 1.0).astype(float)          # 1초 찡그림 / 2초 쉼
            emg_w = {"artifact": 1.0, "frontal_left": 0.9, "frontal_right": 1.0, "frontal_mid": 0.7}
            for ch, r in enumerate(roles):
                if r in emg_w:
                    white = self.rng.normal(0, 1, n + 1)
                    out[:, ch] += np.diff(white) / np.sqrt(2) * EMG_UV * emg_w[r] * on   # 고주파 쪽이 큰 잡음
        spread = {"artifact": 1.0, "frontal_left": 0.25, "frontal_right": 0.25, "frontal_mid": 0.15}
        for ch, r in enumerate(roles):
            out[:, ch] += blink * spread.get(r, 0.05)
        return EEGChunk(t=self._sim_t0 + t, data=out, fs=fs)
