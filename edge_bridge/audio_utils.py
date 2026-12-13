"""PCM / WAV helpers shared by the bridge and the speech adapters."""

from __future__ import annotations

import io
import wave
from array import array

PTT_SAMPLE_RATE = 16000


def pcm_to_wav(pcm: bytes, sample_rate: int = PTT_SAMPLE_RATE, channels: int = 1) -> bytes:
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        w.setnchannels(channels)
        w.setsampwidth(2)
        w.setframerate(sample_rate)
        w.writeframes(pcm)
    return buf.getvalue()


def wav_to_pcm(data: bytes) -> tuple[bytes, int, int, int] | None:
    """WAV bytes -> (pcm, sample_rate, channels, sample_width) or None if not a readable PCM WAV."""
    try:
        with wave.open(io.BytesIO(data), "rb") as w:
            return w.readframes(w.getnframes()), w.getframerate(), w.getnchannels(), w.getsampwidth()
    except (wave.Error, EOFError):
        return None


def pcm16_peak(pcm: bytes) -> int:
    a = array("h")
    a.frombytes(pcm[: len(pcm) & ~1])
    return max((abs(x) for x in a), default=0)
