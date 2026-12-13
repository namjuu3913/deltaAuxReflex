"""config.yaml load / save / live changes.

Values are kept as a plain dict and each module reads what it needs on every update → GUI changes apply from the next update.
Structural values (filter bands, channel on/off, source type) bump `version` and the pipeline rebuilds that part.
"""
from __future__ import annotations

import copy
import os
import threading
from pathlib import Path
from typing import Any

import yaml

# path prefixes that require rebuilding DSP / source when changed
STRUCTURAL = ("source.type", "source.ip", "source.tcp_port", "source.replay_file", "source.fs",
              "dsp.bandpass_hz", "dsp.notch", "channels")


class Config:
    def __init__(self, path: str | Path):
        self.path = Path(path).resolve()
        self.base_dir = self.path.parent
        self._lock = threading.RLock()
        self.data: dict = yaml.safe_load(self.path.read_text(encoding="utf-8"))
        # BCI_DEVICE_IP (environment) overrides source.ip, so the LAN address stays out of the repo
        env_ip = os.environ.get("BCI_DEVICE_IP", "").strip()
        if env_ip:
            self.data.setdefault("source", {})["ip"] = env_ip
        self.version = 0            # number of structural changes
        self.validate()

    # ─── Read ───
    def get(self, path: str, default: Any = None) -> Any:
        with self._lock:
            node: Any = self.data
            for key in path.split("."):
                if isinstance(node, dict) and key in node:
                    node = node[key]
                elif isinstance(node, list) and key.isdigit() and int(key) < len(node):
                    node = node[int(key)]
                else:
                    return default
            return node

    def snapshot(self) -> dict:
        with self._lock:
            return copy.deepcopy(self.data)

    def resolve(self, rel: str) -> Path:
        """Path relative to the config folder → absolute path."""
        p = Path(rel)
        return p if p.is_absolute() else (self.base_dir / p).resolve()

    # ─── Channels ───
    def channels(self) -> list[dict]:
        return list(self.get("channels", []))

    def enabled_channels(self) -> list[dict]:
        return [c for c in self.channels() if c.get("enabled")]

    def channel_by_role(self, role: str) -> list[dict]:
        return [c for c in self.enabled_channels() if c.get("role") == role]

    # ─── Write ───
    def set(self, path: str, value: Any) -> bool:
        """Change a value. Returns whether it was a structural change."""
        with self._lock:
            keys = path.split(".")
            node: Any = self.data
            for key in keys[:-1]:
                node = node[int(key)] if isinstance(node, list) else node.setdefault(key, {})
            last = keys[-1]
            if isinstance(node, list):
                node[int(last)] = value
            else:
                node[last] = value
            structural = any(path.startswith(s) for s in STRUCTURAL)
            if structural:
                self.version += 1
            return structural

    def set_channel_enabled(self, index: int, enabled: bool) -> None:
        with self._lock:
            for c in self.data["channels"]:
                if c["index"] == index:
                    c["enabled"] = bool(enabled)
            self.version += 1

    def save(self, path: str | Path | None = None) -> Path:
        with self._lock:
            out = Path(path) if path else self.path
            text = yaml.safe_dump(self.data, sort_keys=False, allow_unicode=True, default_flow_style=None, width=120)
            out.write_text(text, encoding="utf-8")
            return out

    def validate(self) -> None:
        chans = self.get("channels", [])
        idx = [c["index"] for c in chans]
        if len(set(idx)) != len(idx) or not all(1 <= i <= 8 for i in idx):
            raise ValueError(f"channels.index must be 1..8 with no duplicates: {idx}")
        for c in chans:
            for k in ("index", "name", "role", "enabled"):
                if k not in c:
                    raise ValueError(f"channels entry is missing {k}: {c}")
