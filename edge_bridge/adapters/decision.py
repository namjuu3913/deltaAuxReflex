"""Decision adapter: OpenDecider flight_server UDP protocol (the NIL tactical evade model).

Env: ENABLE_DECISION, DECISION_BASE_URL (udp://host:port), DECISION_MODEL, DECISION_API_KEY (reserved),
     DECISION_TIMEOUT_S.

In the game, Unity's NilLink talks to the decision server directly; this Python client exists for
health checks, scripts and tests, and as the reference for writing your own adapter.

Protocol (little endian), one UDP datagram each way:
  request   UTF-8 JSON {"id": 7, "text": "...", "set": "tactical", "state": {...}}
            {"cmd": "schema", "set": "tactical"} -> JSON {"set", "slots": [...], "questions": {...}}
            {"cmd": "ping"}                      -> JSON {"ok": true}
  response  header '<4sIBBHf' = b"ODR1", id u32, status u8 (0 ok), reserved u8, n u16, server_ms f32
            body   n x float32, in schema slot order
`api_key`, when set, is sent as "key" in every request. The reference server ignores it; a server
behind an authenticating proxy can check it.

    python check_backends.py               # ping every configured backend
"""

from __future__ import annotations

import asyncio
import itertools
import json
import socket
import struct
from typing import Any
from urllib.parse import urlparse

from config import DecisionSettings
from adapters.base import DecisionResult

HEADER = struct.Struct("<4sIBBHf")
MAGIC = b"ODR1"


def parse_udp_url(url: str) -> tuple[str, int]:
    u = urlparse(url if "://" in url else "udp://" + url)
    if u.scheme != "udp" or not u.hostname or not u.port:
        raise ValueError(f"DECISION_BASE_URL must look like udp://host:port, got {url!r}")
    return u.hostname, u.port


class OpenDeciderUdp:
    def __init__(self, cfg: DecisionSettings):
        self.cfg = cfg
        self.enabled = True
        self.host, self.port = parse_udp_url(cfg.base_url)
        self.describe = f"udp://{self.host}:{self.port}" + (f" (model {cfg.model})" if cfg.model else "")
        self._ids = itertools.count(1)

    def _with_key(self, req: dict[str, Any]) -> dict[str, Any]:
        if self.cfg.api_key:
            req["key"] = self.cfg.api_key
        return req

    async def _roundtrip(self, req: dict[str, Any]) -> bytes | None:
        def run() -> bytes | None:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
                s.settimeout(self.cfg.timeout_s)
                s.sendto(json.dumps(self._with_key(req)).encode("utf-8"), (self.host, self.port))
                try:
                    return s.recvfrom(65535)[0]
                except (TimeoutError, socket.timeout, ConnectionResetError):
                    return None

        return await asyncio.to_thread(run)

    async def ping(self) -> bool:
        data = await self._roundtrip({"cmd": "ping"})
        try:
            return bool(data) and json.loads(data).get("ok") is True
        except (ValueError, AttributeError):
            return False

    async def schema(self, question_set: str = "tactical") -> dict[str, Any] | None:
        data = await self._roundtrip({"cmd": "schema", "set": question_set})
        try:
            return json.loads(data) if data else None
        except ValueError:
            return None

    async def decide(self, text: str, *, state: dict[str, Any] | None = None,
                     question_set: str = "tactical") -> DecisionResult | None:
        rid = next(self._ids) & 0x7FFFFFFF
        req: dict[str, Any] = {"id": rid, "text": text, "set": question_set}
        if state:
            req["state"] = state
        data = await self._roundtrip(req)
        if not data or len(data) < HEADER.size or data[:4] != MAGIC:
            return None
        _, rid, status, _, n, server_ms = HEADER.unpack_from(data)
        values = list(struct.unpack_from(f"<{n}f", data, HEADER.size)) if len(data) >= HEADER.size + 4 * n else []
        return DecisionResult(rid, status, values, server_ms)


class DisabledDecision:
    """ENABLE_DECISION=false: every call returns None/False immediately, nothing is sent."""

    enabled = False
    describe = "disabled (ENABLE_DECISION=false)"

    async def ping(self) -> bool:
        return False

    async def schema(self, question_set: str = "tactical") -> dict[str, Any] | None:
        return None

    async def decide(self, text: str, *, state: dict[str, Any] | None = None,
                     question_set: str = "tactical") -> DecisionResult | None:
        return None


def make_decision(cfg: DecisionSettings | None = None):
    cfg = cfg or DecisionSettings()
    return OpenDeciderUdp(cfg) if cfg.enabled else DisabledDecision()

