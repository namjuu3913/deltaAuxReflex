"""config.yaml 로드 / 저장 / 실행 중 변경.

값은 dict 그대로 들고 있고, 각 모듈이 매 갱신마다 필요한 값을 읽는다 → GUI에서 바꾸면 다음 갱신부터 반영.
구조를 바꾸는 값(필터 대역, 채널 on/off, 소스 종류)은 version이 올라가고 파이프라인이 해당 부분을 다시 만든다.
"""
from __future__ import annotations

import copy
import os
import threading
from pathlib import Path
from typing import Any

import yaml

# 바뀌면 DSP / 소스를 다시 만들어야 하는 경로 (접두어)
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
        self.version = 0            # 구조 변경 횟수
        self.validate()

    # ─── 읽기 ───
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
        """config 폴더 기준 상대 경로 → 절대 경로."""
        p = Path(rel)
        return p if p.is_absolute() else (self.base_dir / p).resolve()

    # ─── 채널 ───
    def channels(self) -> list[dict]:
        return list(self.get("channels", []))

    def enabled_channels(self) -> list[dict]:
        return [c for c in self.channels() if c.get("enabled")]

    def channel_by_role(self, role: str) -> list[dict]:
        return [c for c in self.enabled_channels() if c.get("role") == role]

    # ─── 쓰기 ───
    def set(self, path: str, value: Any) -> bool:
        """값 변경. 반환: 구조 변경 여부."""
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
            raise ValueError(f"channels.index는 1..8, 중복 없음이어야 함: {idx}")
        for c in chans:
            for k in ("index", "name", "role", "enabled"):
                if k not in c:
                    raise ValueError(f"channels 항목에 {k} 없음: {c}")
