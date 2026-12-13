"""TTS adapter: text -> streamed audio, forwarded chunk by chunk to Unity.

Env: ENABLE_TTS, TTS_URL, TTS_LANGUAGE, TTS_SPEAKER, TTS_INSTRUCT, TTS_EXTRA, USE_REMOTE_TTS,
     TTS_FIRST_AUDIO_TIMEOUT_S, TTS_IDLE_END_S, TTS_HTTP_PCM_RATE.

Request body (both transports): {"text": ..., "language"?, "speaker"?, "instruct"?, **TTS_EXTRA}

ws:// / wss://  send the body as one JSON text frame. Server replies
                  {"type": "start", "sample_rate": 24000, "format": "pcm_s16le", "channels": 1}
                  <binary PCM chunks>
                  {"type": "end"|"done"} or close   ({"type": "error", "message": ...} on failure)
                Silence for TTS_IDLE_END_S after audio also ends the stream.
http(s)://      POST the body as JSON; response body = a WAV file or raw PCM16 mono at TTS_HTTP_PCM_RATE,
                streamed.
"""

from __future__ import annotations

import asyncio
import itertools
import json
import time
from typing import Any, Callable

import httpx

from audio_utils import wav_to_pcm
from config import TtsSettings
from adapters.base import OnChunk, OnFormat

END_TYPES = {"end", "done", "eos", "finish", "finished", "complete", "completed", "stop"}


class StreamingTts:
    def __init__(self, cfg: TtsSettings, http: httpx.AsyncClient | None = None):
        self.cfg = cfg
        self.enabled = True
        self.remote_acks = cfg.remote_acks
        self.describe = (f"{cfg.url} (language={cfg.language or '-'}, speaker={cfg.speaker or 'server default'}"
                         f"{', instruct=' + cfg.instruct if cfg.instruct else ''}"
                         f"{', extra=' + cfg.extra if cfg.extra else ''}, "
                         f"remote acks={'on' if cfg.remote_acks else 'off'})")
        self._http = http

    def request(self, text: str) -> dict[str, Any]:
        cfg = self.cfg
        req: dict[str, Any] = {"text": text}
        if cfg.language:
            req["language"] = cfg.language
        if cfg.speaker:
            req["speaker"] = cfg.speaker
        if cfg.instruct:
            req["instruct"] = cfg.instruct
        if cfg.extra:
            try:
                extra = json.loads(cfg.extra)
                if isinstance(extra, dict):
                    req |= extra
                else:
                    print("[TTS] TTS_EXTRA must be a JSON object, ignored")
            except json.JSONDecodeError as e:
                print(f"[TTS] TTS_EXTRA is not valid JSON, ignored: {e}")
        return req

    async def stream(self, text: str, on_format: OnFormat, on_chunk: OnChunk) -> None:
        if self.cfg.url.startswith(("ws://", "wss://")):
            await self._stream_ws(text, on_format, on_chunk)
        else:
            await self._stream_http(text, on_format, on_chunk)

    async def _stream_ws(self, text: str, on_format: OnFormat, on_chunk: OnChunk) -> None:
        from websockets.asyncio.client import connect
        from websockets.exceptions import ConnectionClosed

        cfg = self.cfg
        no_audio, server_error = False, ""
        async with connect(cfg.url, max_size=None, open_timeout=3, ping_interval=None) as ws:
            await ws.send(json.dumps(self.request(text), ensure_ascii=False))
            got_audio = False
            while True:
                try:
                    m = await asyncio.wait_for(ws.recv(), cfg.idle_end_s if got_audio else cfg.first_audio_timeout_s)
                except TimeoutError:
                    if not got_audio:
                        no_audio = True
                    # Normal close (1000): raising inside `async with` would close with 1011.
                    await ws.close()
                    break
                except ConnectionClosed:
                    return
                if isinstance(m, bytes):
                    got_audio = True
                    on_chunk(m)
                    continue
                try:
                    msg = json.loads(m)
                except json.JSONDecodeError:
                    print(f"[TTS] unknown text frame: {m[:120]!r}")
                    continue
                kind = str(msg.get("type", "")).lower()
                if kind == "start":
                    on_format(int(msg.get("sample_rate", 24000)), int(msg.get("channels", 1)),
                              str(msg.get("format", "pcm_s16le")))
                elif kind == "error":
                    server_error = str(msg.get("message", msg))
                    await ws.close()
                    break
                elif kind in END_TYPES:
                    return
                else:
                    print(f"[TTS] message: {msg}")
        if server_error:
            raise RuntimeError(f"TTS server error: {server_error}")
        if no_audio:
            raise TimeoutError(f"no TTS audio within {cfg.first_audio_timeout_s:.0f}s "
                               f"(some voice models need TTS_SPEAKER, currently {cfg.speaker or 'unset'})")

    async def _stream_http(self, text: str, on_format: OnFormat, on_chunk: OnChunk) -> None:
        cfg = self.cfg
        if self._http is None:
            self._http = httpx.AsyncClient()
        timeout = httpx.Timeout(cfg.first_audio_timeout_s, read=cfg.first_audio_timeout_s)
        async with self._http.stream("POST", cfg.url, json=self.request(text), timeout=timeout) as r:
            r.raise_for_status()
            first = True
            async for chunk in r.aiter_bytes():
                if not chunk:
                    continue
                if first:
                    first = False
                    if chunk[:4] == b"RIFF":
                        info = wav_to_pcm(chunk) if len(chunk) >= 44 else None
                        rate, ch = (info[1], info[2]) if info else (cfg.http_pcm_rate, 1)
                        on_format(rate, ch, "wav")  # Unity parses the header itself
                    else:
                        on_format(cfg.http_pcm_rate, 1, "pcm_s16le")
                on_chunk(chunk)


class DisabledTts:
    """ENABLE_TTS=false or no TTS_URL: no radio audio; Unity plays its local clips for action acks."""

    enabled = False
    remote_acks = False

    def __init__(self, reason: str):
        self.describe = f"disabled ({reason})"

    async def stream(self, text: str, on_format: OnFormat, on_chunk: OnChunk) -> None:
        return None


def make_tts(cfg: TtsSettings | None = None, http: httpx.AsyncClient | None = None):
    cfg = cfg or TtsSettings()
    if not cfg.enabled:
        return DisabledTts("ENABLE_TTS=false")
    if not cfg.url:
        return DisabledTts("TTS_URL not set")
    return StreamingTts(cfg, http)


# ---------------------------------------------------------------------------
# Bridge helper: one synthesized line -> TTS_START, binary chunks..., TTS_END
# ---------------------------------------------------------------------------

_tts_ids = itertools.count(1)


async def synthesize_and_send(
    text: str,
    *,
    tts,
    emit_json: Callable[[dict[str, Any]], Any],
    emit_bytes: Callable[[bytes], Any],
    lock: asyncio.Lock,
) -> int:
    """Serialized by `lock` so two replies never interleave on the wire. Returns audio bytes sent."""
    text = text.strip()
    if not text or not tts.enabled:
        return 0
    async with lock:
        sid = next(_tts_ids)
        t0 = time.perf_counter()
        started, sent, first_ms = False, 0, None

        def on_format(rate: int, channels: int, fmt: str) -> None:
            nonlocal started
            if started:
                return
            started = True
            emit_json({"type": "TTS_START", "id": sid, "sample_rate": rate, "channels": channels,
                       "format": fmt, "text": text})

        def on_chunk(b: bytes) -> None:
            nonlocal sent, first_ms
            if not started:
                on_format(24000, 1, "pcm_s16le")  # audio without a header: assume 24 kHz PCM16 mono
            if first_ms is None:
                first_ms = (time.perf_counter() - t0) * 1000
            sent += len(b)
            emit_bytes(b)

        try:
            await tts.stream(text, on_format, on_chunk)
        except Exception as e:
            print(f"[TTS] failed ({text!r}): {type(e).__name__}: {e}")
        finally:
            if started:
                emit_json({"type": "TTS_END", "id": sid})
        if sent:
            print(f"[TTS] {text!r} first audio {first_ms:.0f}ms, {sent}B, {(time.perf_counter() - t0) * 1000:.0f}ms")
        return sent
