"""Synthetic EEG — for testing the pipeline and GUI without hardware.

Generates alpha, theta and low-beta components matching each channel role (config.channels.role) and slowly changes amplitudes per mode.
  calm  : baseline state
  relax : alpha ↑, beta ↓              (inattention)
  focus : Fz theta ↑, alpha ↓          (cognitive load)
  panic : frontal low beta ↑ (more on the right), right alpha ↓ (withdrawal asymmetry)
  frown : brain signal stays calm + frowning (1 s on / 2 s off, repeating) — broadband muscle noise on the forehead channels
Blinks (large low-frequency bumps) are added to the artifact channel (Fp1) and partly spread to the frontal channels.
Change mode at runtime like send_command("mode panic"). With realtime=False, each call immediately generates chunk_s (for tests).
"""
from __future__ import annotations

import time

import numpy as np

from ..config import Config
from ..types import N_CHANNELS, EEGChunk
from .base import EEGSource

# amplitude per role (alpha, theta, low_beta) in µV
MODES = {
    "calm":  {"frontal_left": (8, 4, 3),   "frontal_right": (8, 4, 3),    "frontal_mid": (7, 5, 3)},
    "relax": {"frontal_left": (14, 4, 2),  "frontal_right": (14, 4, 2),   "frontal_mid": (12, 5, 2)},
    "focus": {"frontal_left": (7, 5, 3),   "frontal_right": (7, 5, 3),    "frontal_mid": (5, 12, 3)},
    "panic": {"frontal_left": (6, 4, 8),   "frontal_right": (3.5, 4, 11), "frontal_mid": (5, 5, 7)},
}
MODES["frown"] = MODES["calm"]
EMG_UV = 25.0   # frowning muscle noise RMS (µV, broadband)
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
        self._ou = np.zeros((N_CHANNELS, 3))     # slow random fluctuation of per-band amplitude (real EEG variability)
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
        # amplitude: time constant 1.5 s toward the target
        k = 1.0 - np.exp(-(n / fs) / 1.5)
        self._amp += (self._target_amp() - self._amp) * k
        # slow fluctuation: OU process (time constant 2 s) → amplitude × exp(0.2·ou) ≈ log-power std 0.4
        dt = n / fs
        self._ou += -self._ou * dt / 2.0 + np.sqrt(2 * dt / 2.0) * self.rng.normal(0, 1, self._ou.shape)
        var = np.exp(0.2 * self._ou)
        roles = self._roles()
        noise_uv = float(self.cfg.get("source.mock.noise_uv", 3.0))
        out = np.empty((n, N_CHANNELS))
        for ch in range(N_CHANNELS):
            a, th, b = self._amp[ch] * var[ch]
            # let amplitude fluctuate slowly (bursts like real EEG)
            mod = 1.0 + 0.3 * np.sin(2 * np.pi * 0.2 * t + self._phase[ch, 3])
            sig = (a * mod * np.sin(2 * np.pi * 10.0 * t + self._phase[ch, 0])
                   + th * np.sin(2 * np.pi * 6.0 * t + self._phase[ch, 1])
                   + b * np.sin(2 * np.pi * 16.0 * t + self._phase[ch, 2])
                   + 4.0 * np.sin(2 * np.pi * 60.0 * t)                       # mains
                   + self.rng.normal(0, noise_uv, n))
            out[:, ch] = self._dc[ch] + sig
        # blink: large bump on the artifact channel (0.3 s, 200 µV), partly on frontal channels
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
            on = (np.fmod(t, 3.0) < 1.0).astype(float)          # 1 s frown / 2 s rest
            emg_w = {"artifact": 1.0, "frontal_left": 0.9, "frontal_right": 1.0, "frontal_mid": 0.7}
            for ch, r in enumerate(roles):
                if r in emg_w:
                    white = self.rng.normal(0, 1, n + 1)
                    out[:, ch] += np.diff(white) / np.sqrt(2) * EMG_UV * emg_w[r] * on   # noise weighted toward high frequencies
        spread = {"artifact": 1.0, "frontal_left": 0.25, "frontal_right": 0.25, "frontal_mid": 0.15}
        for ch, r in enumerate(roles):
            out[:, ch] += blink * spread.get(r, 0.05)
        return EEGChunk(t=self._sim_t0 + t, data=out, fs=fs)
