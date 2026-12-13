"""Check every backend configured in .env without starting the game.

    python check_backends.py            # config + reachability
    python check_backends.py --llm      # also send one tiny chat request to the LLM

Disabled stages (ENABLE_*=false) are reported as skipped, never as errors.
"""

from __future__ import annotations

import argparse
import asyncio
import sys

import httpx

from adapters import make_decision, make_llm, make_stt, make_tts
from config import DOTENV_FILE, load_settings


async def reachable(url: str) -> str:
    if url.startswith(("ws://", "wss://")):
        from websockets.asyncio.client import connect

        try:
            async with connect(url, open_timeout=3):
                return "reachable"
        except Exception as e:
            return f"UNREACHABLE ({type(e).__name__})"
    try:
        async with httpx.AsyncClient() as c:
            r = await c.get(url, timeout=3)
            return f"reachable (HTTP {r.status_code} on GET)"
    except Exception as e:
        return f"UNREACHABLE ({type(e).__name__})"


async def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--llm", action="store_true", help="send one short chat request to the LLM")
    args = ap.parse_args()
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")

    s = load_settings()
    print(f".env : {DOTENV_FILE or 'not found (environment / defaults only)'}")

    llm = make_llm(s.llm)
    print(f"LLM      : {llm.describe}")
    if llm.enabled and args.llm:
        try:
            msg = await llm.chat([{"role": "user", "content": "Reply with: radio check OK"}], tools=[])
            print(f"           reply: {(msg.content or '').strip()[:80]!r}")
        except Exception as e:
            print(f"           FAILED: {type(e).__name__}: {e}")

    stt = make_stt(s.stt)
    print(f"STT      : {stt.describe}" + (f"  -> {await reachable(s.stt.url)}" if stt.enabled else ""))

    tts = make_tts(s.tts)
    print(f"TTS      : {tts.describe}" + (f"  -> {await reachable(s.tts.url)}" if tts.enabled else ""))

    dec = make_decision(s.decision)
    line = f"DECISION : {dec.describe}"
    if dec.enabled:
        line += "  -> " + ("online" if await dec.ping() else "no answer to ping")
    print(line)
    return 0


if __name__ == "__main__":
    sys.exit(asyncio.run(main()))
