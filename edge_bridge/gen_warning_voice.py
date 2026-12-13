"""Pre-render the 19 cockpit voice warnings (short English lines) with your TTS server.

The repo ships these WAVs (Qwen3-TTS CustomVoice speaker "Vivian"). Run this against your own TTS server to
re-render
deltaAuxReflexUnity/Assets/DeltaAux/Resources/Voice/vo_<id>.wav (CockpitAudio loads them as
Resources "Voice/vo_<id>"; missing files are simply not played).

Uses TTS_URL from .env, with its own voice settings so the warnings can use a different voice from
the radio:
    VOICE_SPEAKER   speaker / voice name for the warnings   (default: TTS_SPEAKER, else server default)
    VOICE_LANGUAGE  language field                          (default: "English")
    VOICE_INSTRUCT  style prompt for instruct-capable models (default: a calm neutral female voice)
Set VOICE_INSTRUCT= (empty) to send no style prompt.

Output: mono 16-bit WAV, leading/trailing silence trimmed, peak-normalized to -1 dBFS, 5 ms / 20 ms fades.

    python gen_warning_voice.py                     # all 19 lines
    python gen_warning_voice.py pull_up hull_low    # only these ids
    python gen_warning_voice.py --out ./voice_out   # another folder
    python gen_warning_voice.py --list              # print ids and phrases, no TTS calls
"""

from __future__ import annotations

import argparse
import asyncio
import dataclasses
import os
import sys
import wave
from array import array
from pathlib import Path

from audio_utils import wav_to_pcm
from config import REPO_ROOT, TtsSettings
from adapters.tts import StreamingTts

# id -> phrase. Keep each to 1-2 words: the tone comes first, the voice says what.
LINES: dict[str, str] = {
    # warnings
    "msl_launch": "Missile launch",
    "pull_up": "Pull up",
    "lock_warn": "Lock warning",
    "hull_low": "Hull critical",
    "evasive": "Evasive",
    "ai_override": "AI control",
    # threats detected
    "threat_sam": "SAM",
    "threat_aaa": "Triple A",
    "threat_manpads": "Man pads",
    # countermeasures
    "flare": "Flare",
    "chaff": "Chaff",
    # links
    "link_lost": "Link lost",
    "link_restored": "Link restored",
    # targeting / results
    "msl_full": "Locks full",
    "priority": "Targets assigned",
    # modes
    "layer3": "Layer three",
    "layer2": "Layer two",
    "layer1": "Layer one",
    "barebone": "Barebone",
}

DEFAULT_OUT = REPO_ROOT / "deltaAuxReflexUnity/Assets/DeltaAux/Resources/Voice"
DEFAULT_INSTRUCT = "A calm, clear, neutral female voice. Short cockpit warning, steady pace, no emotion."
SILENCE = 0.02      # fraction of peak treated as silence when trimming
PAD_S = 0.02        # silence kept around the trimmed voice
PEAK = 0.891        # -1 dBFS


def voice_settings() -> TtsSettings:
    base = TtsSettings()
    return dataclasses.replace(
        base,
        enabled=True,
        speaker=os.environ.get("VOICE_SPEAKER", base.speaker).strip(),
        language=os.environ.get("VOICE_LANGUAGE", "English").strip(),
        instruct=os.environ.get("VOICE_INSTRUCT", DEFAULT_INSTRUCT).strip(),
    )


def process(pcm: bytes, rate: int) -> array:
    a = array("h")
    a.frombytes(pcm[: len(pcm) & ~1])
    if not a:
        return a
    peak = max(abs(x) for x in a) or 1
    thr = peak * SILENCE
    first = next(i for i, x in enumerate(a) if abs(x) > thr)
    last = len(a) - next(i for i, x in enumerate(reversed(a)) if abs(x) > thr)
    pad = int(PAD_S * rate)
    a = a[max(0, first - pad): min(len(a), last + pad)]
    gain = PEAK * 32767 / peak
    fi, fo = int(0.005 * rate), int(0.02 * rate)
    n = len(a)
    out = array("h", bytes(2 * n))
    for i, x in enumerate(a):
        env = min(1.0, i / fi if fi else 1.0, (n - 1 - i) / fo if fo else 1.0)
        out[i] = max(-32767, min(32767, int(x * gain * env)))
    return out


async def render(tts: StreamingTts, text: str) -> tuple[bytes, int, int]:
    fmt = {"rate": 24000, "ch": 1, "kind": "pcm_s16le"}
    chunks: list[bytes] = []

    def on_format(rate: int, ch: int, kind: str) -> None:
        fmt.update(rate=rate, ch=ch, kind=kind)

    await tts.stream(text, on_format, chunks.append)
    data = b"".join(chunks)
    if fmt["kind"] == "wav" or data[:4] == b"RIFF":
        info = wav_to_pcm(data)
        if info is None:
            raise RuntimeError("bad WAV from server")
        data, fmt["rate"], fmt["ch"], _ = info
    return data, fmt["rate"], fmt["ch"]


async def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("ids", nargs="*", help="subset of ids (default: all)")
    ap.add_argument("--out", type=Path, default=DEFAULT_OUT)
    ap.add_argument("--list", action="store_true", help="print the lines and exit")
    args = ap.parse_args()
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")

    if args.list:
        for i, text in LINES.items():
            print(f"vo_{i:16s} {text}")
        return 0
    ids = args.ids or list(LINES)
    unknown = [i for i in ids if i not in LINES]
    if unknown:
        print(f"unknown ids: {unknown}")
        return 2

    cfg = voice_settings()
    if not cfg.url:
        print("TTS_URL is not set (see .env.example)")
        return 2
    tts = StreamingTts(cfg)
    args.out.mkdir(parents=True, exist_ok=True)
    print(f"TTS {cfg.url} speaker={cfg.speaker or 'server default'!r} language={cfg.language!r}"
          f" instruct={cfg.instruct!r} -> {args.out}")
    failed = 0
    for i in ids:
        try:
            pcm, rate, ch = await render(tts, LINES[i])
            if ch != 1:
                raise RuntimeError(f"{ch} channels, expected mono")
            a = process(pcm, rate)
            if not a:
                raise RuntimeError("no audio")
            path = args.out / f"vo_{i}.wav"
            with wave.open(str(path), "wb") as w:
                w.setnchannels(1)
                w.setsampwidth(2)
                w.setframerate(rate)
                w.writeframes(a.tobytes())
            print(f"  {i:16s} {LINES[i]!r:20s} {len(a) / rate:.2f}s")
        except Exception as e:
            failed += 1
            print(f"  {i:16s} FAILED: {type(e).__name__}: {e}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(asyncio.run(main()))
