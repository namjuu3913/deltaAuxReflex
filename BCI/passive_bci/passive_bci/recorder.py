"""Recording — session_logs/bci_<time>_raw.csv (raw signal), _state.csv (state), _meta.json (settings copy).

Time is Unix seconds → aligned with the game session log's "clock" event (same Unix time).
_raw.csv can be replayed directly with the replay source.
"""
from __future__ import annotations

import csv
import json
import time
from pathlib import Path

import numpy as np

from .state.features import FEATURE_NAMES
from .types import N_CHANNELS, EEGChunk, StateEstimate


class Recorder:
    def __init__(self, out_dir: Path, config_snapshot: dict):
        out_dir.mkdir(parents=True, exist_ok=True)
        self.stamp = time.strftime("%Y%m%d_%H%M%S")
        self.base = out_dir / f"bci_{self.stamp}"
        (self.base.parent / f"{self.base.name}_meta.json").write_text(
            json.dumps({"started": self.stamp, "unix_start": time.time(), "config": config_snapshot}, indent=2),
            encoding="utf-8")
        self._raw_f = open(f"{self.base}_raw.csv", "w", newline="", encoding="utf-8")
        self._raw = csv.writer(self._raw_f)
        self._raw.writerow(["unix_time"] + [f"ch{i + 1}" for i in range(N_CHANNELS)])
        self._st_f = open(f"{self.base}_state.csv", "w", newline="", encoding="utf-8")
        self._st = csv.writer(self._st_f)
        self._st_header = False

    def raw(self, chunk: EEGChunk) -> None:
        for t, row in zip(chunk.t, chunk.data):
            self._raw.writerow([f"{t:.6f}"] + [f"{v:.3f}" for v in row])

    def state(self, est: StateEstimate) -> None:
        zk = list(FEATURE_NAMES)
        qk = list(est.quality)
        if not self._st_header:
            self._st.writerow(["unix_time", "seq", "panic", "relax", "load", "label", "gated", "gate_reasons",
                               "calibrated", "override_eligible", "override_held_s", "override_reason", "emg_level",
                               "override_latched", "readiness", "panic_fast"]
                              + [f"z_{k}" for k in zk] + [f"q_{k}" for k in qk])
            self._st_header = True
            self._zk, self._qk = zk, qk
        self._st.writerow([f"{est.t:.4f}", est.seq, f"{est.panic:.4f}", f"{est.relax:.4f}", f"{est.load:.4f}",
                           est.label, int(est.gated), "|".join(est.gate_reasons), int(est.calibrated),
                           int(est.override.eligible), f"{est.override.held_s:.2f}", est.override.reason,
                           f"{est.emg:.2f}", int(est.override.latched), f"{est.readiness:.3f}", f"{est.panic_fast:.3f}"]
                          + [f"{est.z.get(k, np.nan):.3f}" for k in self._zk]
                          + [est.quality.get(k, "") for k in self._qk])

    def close(self) -> None:
        self._raw_f.close()
        self._st_f.close()
