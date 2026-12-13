"""Adapter interfaces. Implement one of these to plug in your own backend.

Each adapter is a small object with one async method. The bridge only talks to these interfaces,
so swapping a backend means writing a class with the same method and returning it from the
matching `make_*` factory (adapters/llm.py, stt.py, tts.py, decision.py).
"""

from __future__ import annotations

from typing import Any, Callable, Protocol, runtime_checkable

# TTS stream callbacks
OnFormat = Callable[[int, int, str], None]   # sample_rate, channels, format ("pcm_s16le" | "wav")
OnChunk = Callable[[bytes], None]


@runtime_checkable
class LlmAdapter(Protocol):
    """Chat model with tool calling (OpenAI Chat Completions semantics)."""

    enabled: bool
    describe: str

    async def chat(self, messages: list[dict[str, Any]], tools: list[dict[str, Any]]) -> Any:
        """Return one assistant message object exposing `.content` and `.tool_calls`
        (each tool call has `.function.name` and `.function.arguments` as a JSON string)."""
        ...


@runtime_checkable
class SttAdapter(Protocol):
    """Speech-to-text."""

    enabled: bool
    describe: str

    async def transcribe(self, wav: bytes) -> str:
        """16-bit mono WAV bytes -> recognized text ('' = nothing usable)."""
        ...


@runtime_checkable
class TtsAdapter(Protocol):
    """Streaming text-to-speech."""

    enabled: bool
    describe: str

    async def stream(self, text: str, on_format: OnFormat, on_chunk: OnChunk) -> None:
        """Synthesize `text`. Call on_format once (if the format is known) and on_chunk per audio chunk."""
        ...


@runtime_checkable
class DecisionAdapter(Protocol):
    """Low-latency tactical decision model (OpenDecider-compatible)."""

    enabled: bool
    describe: str

    async def ping(self) -> bool: ...

    async def decide(self, text: str, *, state: dict[str, Any] | None = None,
                     question_set: str = "tactical") -> "DecisionResult | None":
        """None when disabled / unreachable."""
        ...


class DecisionResult:
    """Numbers returned by the decision server, in schema slot order."""

    __slots__ = ("id", "status", "values", "server_ms")

    def __init__(self, id: int, status: int, values: list[float], server_ms: float):
        self.id, self.status, self.values, self.server_ms = id, status, values, server_ms

    @property
    def ok(self) -> bool:
        return self.status == 0

    def __repr__(self) -> str:
        return f"DecisionResult(id={self.id}, status={self.status}, values={self.values}, server_ms={self.server_ms:.1f})"
