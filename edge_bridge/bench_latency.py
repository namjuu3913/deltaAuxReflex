"""Latency benchmark for the voice copilot backends (no Unity needed).

Measures, against the endpoints in .env:
  stt        WAV upload -> recognized text
  command    text -> LLM tool call -> first TACTICAL_ACTION ready to send (the bridge's own path)
  ptt        stt + command: PTT release -> action ready (Unity transport not included)
  tts_first  TTS request -> first audio chunk
  tts_total  TTS request -> last audio chunk
  priority   Unity TargetPriority LLM request (JSON schema) for N enemies

Usage:
  python bench_latency.py                       # 10 runs of every enabled stage
  python bench_latency.py --runs 30 --stages command,priority
  python bench_latency.py --wav my_cmd1.wav --wav my_cmd2.wav
  python bench_latency.py --json results.json

Without --wav, the command audio is rendered once with the TTS server (needs ENABLE_TTS) and
resampled to 16 kHz mono like the Unity PTT stream. Each render is checked with STT first: a clip that
STT does not read back as the original text is re-rendered (--render-tries), so one odd TTS
pronunciation does not turn every run of that command into a "Say again." Your own recordings give more realistic STT numbers.
Stages whose backend is disabled or not configured are skipped.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import re
import statistics
import struct
import sys
import time
from pathlib import Path
from typing import Any, Awaitable, Callable

import audio_utils as au
import bridge
from adapters import make_llm as make_llm_adapter, make_stt, make_tts

NO_ACTION: dict[str, int] = {"command": 0, "ptt": 0}   # measured runs where the LLM replied instead of calling a tool

STAGES = ("stt", "command", "ptt", "tts_first", "tts_total", "priority")

DEFAULT_COMMANDS = [
    "Fire a missile at the nearest target.",
    "Turn on CIWS.",
    "Switch to evade mode.",
    "Show the radar layer.",
]
DEFAULT_TTS_LINES = [
    "Missile launch detected, break right.",
    "CIWS active, missile defense.",
    "Copy, two targets locked.",
]

# Same system prompt / request shape as Runtime/AI/TargetPriority.cs
PRIORITY_SYSTEM = (
    "You are the tactical targeting officer of a single-seat space fighter. "
    "Decide what the pilot must hit FIRST right now. Targets are enemy ships (E#) and enemy homing missiles flying at us (M#). "
    "An incoming missile close to impact can be shot down with guns or dodged; a launcher keeps firing until it is destroyed. "
    "Consider the pilot's ship state (hull, stress, weapons). Our homing missiles can only be fired at ships (E#); one kills any ship. "
    "Do not waste homing missiles on harmless targets when stock is low. "
    "Ground air defenses: a SAM site fires long-range radar missiles; a SPAAG is a radar/optical twin-gun that is deadly inside 2 km; "
    "a MANPADS team fires short-range heat-seeking missiles inside 3 km and gives no warning before launch. "
    "Answer only JSON: 'order' = every target id, most urgent first; 'missiles' = ship ids to lock our homing missiles on "
    "(at most the ready launch slots, may be empty); 'why' = one short sentence."
)
ENEMY_TEMPLATES = [
    "SAM site at 1 o'clock, low, far ({d} m). Its search radar sees us.",
    "Enemy fighter drone at 11 o'clock, level, medium range ({d} m), closing at 180 m/s.",
    "Self-propelled anti-aircraft gun (SPAAG) at 3 o'clock, low, close ({d} m). Its gun range is 2000 m.",
    "MANPADS team at 9 o'clock, low, medium range ({d} m).",
]


# ---------------------------------------------------------------------------
# helpers
# ---------------------------------------------------------------------------


def resample_to_16k_mono(pcm: bytes, rate: int, channels: int) -> bytes:
    """Linear resample of 16-bit PCM to 16 kHz mono (good enough for STT input)."""
    n = len(pcm) // 2
    s = struct.unpack(f"<{n}h", pcm[: n * 2])
    if channels > 1:
        s = [sum(s[i:i + channels]) // channels for i in range(0, len(s) - channels + 1, channels)]
    if rate == au.PTT_SAMPLE_RATE or not s:
        out = s
    else:
        step = rate / au.PTT_SAMPLE_RATE
        m = int(len(s) / step)
        out = []
        for i in range(m):
            x = i * step
            j = int(x)
            f = x - j
            b = s[j + 1] if j + 1 < len(s) else s[j]
            out.append(int(s[j] + (b - s[j]) * f))
    return struct.pack(f"<{len(out)}h", *out)


async def render_tts_wav(tts: Any, text: str) -> bytes:
    """Render `text` with the TTS server and return a 16 kHz mono WAV (PTT format)."""
    fmt = {"rate": 24000, "ch": 1, "kind": "pcm_s16le"}
    buf = bytearray()

    def on_format(rate: int, ch: int, kind: str) -> None:
        fmt.update(rate=rate, ch=ch, kind=kind)

    await tts.stream(text, on_format, buf.extend)
    data = bytes(buf)
    if fmt["kind"] == "wav" or data[:4] == b"RIFF":
        info = au.wav_to_pcm(data)
        if info is None:
            raise ValueError("TTS returned an unreadable WAV")
        pcm, rate, ch = info[0], info[1], info[2]
    else:
        pcm, rate, ch = data, fmt["rate"], fmt["ch"]
    return au.pcm_to_wav(resample_to_16k_mono(pcm, rate, ch))


def _norm(s: str) -> str:
    return " ".join(re.sub(r"[^a-z0-9 ]+", " ", s.lower()).split())


async def render_checked(tts: Any, stt: Any, text: str, tries: int) -> bytes | None:
    """Render `text` with TTS and keep it only if STT reads it back as `text`.

    TTS output varies per render; an odd pronunciation (e.g. of "CIWS") can be misheard by STT,
    and that one clip would then be reused for every run. Re-render up to `tries` times, else drop it.
    """
    for attempt in range(1, tries + 1):
        try:
            wav = await render_tts_wav(tts, text)
        except Exception as e:
            print(f"  could not render {text!r}: {type(e).__name__}: {e}")
            return None
        if stt is None:
            return wav
        heard = await stt.transcribe(wav)
        if _norm(heard) == _norm(text):
            return wav
        print(f"  render {attempt}/{tries} of {text!r} was heard as {heard!r}, re-rendering")
    print(f"  dropped {text!r}: STT never read it back correctly")
    return None


def priority_request(model: str, n_enemies: int, n_missiles: int = 1) -> dict[str, Any]:
    lines, ship_ids = [], []
    for i in range(n_enemies):
        eid = f"E{i + 1}"
        ship_ids.append(eid)
        lines.append(f"{eid} T{i + 1}: " + ENEMY_TEMPLATES[i % len(ENEMY_TEMPLATES)].format(d=1500 + 700 * i))
    for i in range(n_missiles):
        lines.append(f"M{i + 1} R{i + 1}: Enemy homing missile at 2 o'clock, level, close ({900 + 300 * i} m), "
                     f"closing at 650 m/s, impact in about {1.4 + 0.5 * i:.1f} s - impact imminent. "
                     "It can be shot down with guns or dodged with a boost.")
    all_ids = ship_ids + [f"M{i + 1}" for i in range(n_missiles)]
    prompt = ("Own ship: hull 78%, pilot stress CALM, speed 240 m/s, altitude unknown, boost 3.0 s left, weapon gun. "
              "Homing missiles left 4, ready launch slots 2. Gun ready, rifle 30 rounds, 120 mm cannon ready.\n"
              "Mission: Survive and destroy the enemy missile launchers.\nTargets:\n" + "\n".join(lines))
    schema = {
        "type": "object",
        "properties": {
            "order": {"type": "array", "items": {"type": "string", "enum": all_ids}},
            "missiles": {"type": "array", "items": {"type": "string", "enum": ship_ids}, "maxItems": 2},
            "why": {"type": "string", "maxLength": 100},
        },
        "required": ["order", "missiles", "why"],
    }
    return {
        "model": model,
        "messages": [{"role": "system", "content": PRIORITY_SYSTEM}, {"role": "user", "content": prompt}],
        "temperature": 0,
        "max_tokens": 160,
        "chat_template_kwargs": {"enable_thinking": False},
        "response_format": {"type": "json_schema", "json_schema": {"name": "priority", "schema": schema}},
    }


def summarize(ms: list[float]) -> dict[str, float]:
    s = sorted(ms)
    p95 = s[min(len(s) - 1, max(0, round(0.95 * (len(s) - 1))))]
    return {"n": len(s), "median": statistics.median(s), "p95": p95, "min": s[0], "max": s[-1],
            "mean": statistics.fmean(s)}


async def timed(fn: Callable[[], Awaitable[Any]]) -> tuple[float, Any]:
    t0 = time.perf_counter()
    r = await fn()
    return (time.perf_counter() - t0) * 1000.0, r


# ---------------------------------------------------------------------------
# stages
# ---------------------------------------------------------------------------


async def command_to_action_ms(llm_call: Any, text: str) -> tuple[float, int]:
    """bridge.process_command with a sink that timestamps the first action (no Unity, no TTS)."""
    state = bridge.BridgeState()
    first: list[float] = []

    async def sink(_action: dict[str, Any]) -> int:
        if not first:
            first.append(time.perf_counter())
        return 0   # no client: the bridge does not wait for ACTION_RESULT

    t0 = time.perf_counter()
    actions = await bridge.process_command(text, state=state, llm=llm_call, sink=sink, speak=None)
    t1 = first[0] if first else time.perf_counter()
    return (t1 - t0) * 1000.0, len(actions)


async def run(args: argparse.Namespace) -> int:
    settings = bridge.SETTINGS
    stages = [s.strip() for s in args.stages.split(",") if s.strip()]
    bad = [s for s in stages if s not in STAGES]
    if bad:
        print(f"unknown stage(s): {bad}; choose from {', '.join(STAGES)}")
        return 2

    llm_adapter = make_llm_adapter(settings.llm)
    llm_call = bridge.make_llm_call(llm_adapter)
    stt = make_stt(settings.stt)
    tts = make_tts(settings.tts)
    print("Endpoints:")
    print(f"  LLM : {llm_adapter.describe}")
    print(f"  STT : {stt.describe}")
    print(f"  TTS : {tts.describe}")
    print(f"  runs: {args.runs} (+{args.warmup} warm-up each)\n")

    skip: dict[str, str] = {}
    if not llm_adapter.enabled:
        for s in ("command", "ptt", "priority"):
            skip[s] = "LLM not configured"
    if not stt.enabled:
        for s in ("stt", "ptt"):
            skip[s] = "STT disabled"
    if not tts.enabled:
        for s in ("tts_first", "tts_total"):
            skip[s] = "TTS disabled"

    # command audio for stt / ptt
    clips: list[tuple[str, bytes]] = []
    if any(s in stages and s not in skip for s in ("stt", "ptt")):
        if args.wav:
            for p in args.wav:
                clips.append((Path(p).name, Path(p).read_bytes()))
        elif tts.enabled:
            print("Rendering command audio with TTS (use --wav for real recordings)…")
            for text in DEFAULT_COMMANDS:
                wav = await render_checked(tts, stt if stt.enabled else None, text, args.render_tries)
                if wav is not None:
                    clips.append((text, wav))
        if not clips:
            for s in ("stt", "ptt"):
                skip.setdefault(s, "no command audio (pass --wav or enable TTS)")

    results: dict[str, list[float]] = {s: [] for s in stages}
    errors: dict[str, int] = {s: 0 for s in stages}

    async def measure(stage: str, i: int, fn: Callable[[], Awaitable[float]]) -> None:
        try:
            ms = await fn()
        except Exception as e:
            errors[stage] += 1
            print(f"  {stage} run {i}: {type(e).__name__}: {e}")
            return
        if i >= args.warmup:
            results[stage].append(ms)

    total = args.runs + args.warmup
    for i in range(total):
        if "stt" in stages and "stt" not in skip:
            name, wav = clips[i % len(clips)]
            await measure("stt", i, lambda wav=wav: _stt_ms(stt, wav))
        if "command" in stages and "command" not in skip:
            text = DEFAULT_COMMANDS[i % len(DEFAULT_COMMANDS)]
            await measure("command", i, lambda text=text: _cmd_ms(llm_call, text, i >= args.warmup))
        if "ptt" in stages and "ptt" not in skip:
            name, wav = clips[i % len(clips)]
            await measure("ptt", i, lambda wav=wav: _ptt_ms(stt, llm_call, wav, i >= args.warmup))
        if any(s in stages and s not in skip for s in ("tts_first", "tts_total")):
            line = DEFAULT_TTS_LINES[i % len(DEFAULT_TTS_LINES)]
            try:
                first_ms, total_ms = await _tts_ms(tts, line)
                if i >= args.warmup:
                    if "tts_first" in stages:
                        results["tts_first"].append(first_ms)
                    if "tts_total" in stages:
                        results["tts_total"].append(total_ms)
            except Exception as e:
                for s in ("tts_first", "tts_total"):
                    if s in stages:
                        errors[s] += 1
                print(f"  tts run {i}: {type(e).__name__}: {e}")
        if "priority" in stages and "priority" not in skip:
            for n in args.enemies:
                key = f"priority_{n}"
                results.setdefault(key, [])
                errors.setdefault(key, 0)
                try:
                    ms = await _priority_ms(settings.llm, n)
                    if i >= args.warmup:
                        results[key].append(ms)
                except Exception as e:
                    errors[key] += 1
                    print(f"  {key} run {i}: {type(e).__name__}: {e}")
        print(f"  run {i + 1}/{total}{' (warm-up)' if i < args.warmup else ''} done", flush=True)

    # report
    rows: dict[str, Any] = {}
    print("\nStage                  n   median     p95      min      max   (ms)")
    for stage in stages + [k for k in results if k.startswith("priority_")]:
        if stage == "priority":
            continue
        if stage in skip:
            print(f"{stage:<20} skipped: {skip[stage]}")
            rows[stage] = {"skipped": skip[stage]}
            continue
        ms = results.get(stage, [])
        if not ms:
            print(f"{stage:<20} no successful runs ({errors.get(stage, 0)} errors)")
            rows[stage] = {"errors": errors.get(stage, 0)}
            continue
        s = summarize(ms)
        s["errors"] = errors.get(stage, 0)
        if stage in NO_ACTION:
            s["no_action"] = NO_ACTION[stage]
        rows[stage] = s
        print(f"{stage:<20} {s['n']:>3} {s['median']:>8.0f} {s['p95']:>7.0f} {s['min']:>8.0f} {s['max']:>8.0f}"
              + (f"   ({s['errors']} errors)" if s["errors"] else "")
              + (f"   ({s['no_action']} without a tool call)" if s.get("no_action") else ""))
    if "priority" in stages and "priority" in skip:
        print(f"{'priority':<20} skipped: {skip['priority']}")
        rows["priority"] = {"skipped": skip["priority"]}

    if args.json:
        out = {
            "time": time.strftime("%Y-%m-%dT%H:%M:%S"),
            "runs": args.runs, "warmup": args.warmup,
            "llm_model": settings.llm.model, "stt_language": settings.stt.language,
            "tts_speaker": settings.tts.speaker, "audio": "wav files" if args.wav else "tts-rendered",
            "results": rows,
        }
        Path(args.json).write_text(json.dumps(out, indent=2), encoding="utf-8")
        print(f"\nSaved {args.json}")
    return 0


async def _cmd_ms(llm_call: Any, text: str, counted: bool) -> float:
    ms, n = await command_to_action_ms(llm_call, text)
    if counted and n == 0:
        NO_ACTION["command"] += 1
    return ms


async def _stt_ms(stt: Any, wav: bytes) -> float:
    ms, text = await timed(lambda: stt.transcribe(wav))
    if not text:
        raise ValueError("empty transcript")
    return ms


async def _ptt_ms(stt: Any, llm_call: Any, wav: bytes, counted: bool = True) -> float:
    t0 = time.perf_counter()
    text = await stt.transcribe(wav)
    if not text:
        raise ValueError("empty transcript")
    stt_ms = (time.perf_counter() - t0) * 1000.0
    cmd_ms, n = await command_to_action_ms(llm_call, text)
    if counted and n == 0:
        NO_ACTION["ptt"] += 1
    return stt_ms + cmd_ms


async def _tts_ms(tts: Any, text: str) -> tuple[float, float]:
    t0 = time.perf_counter()
    first: list[float] = []
    last: list[float] = [t0]

    def on_chunk(_b: bytes) -> None:
        now = time.perf_counter()
        if not first:
            first.append(now)
        last[0] = now

    await tts.stream(text, lambda *_: None, on_chunk)
    if not first:
        raise ValueError("no audio")
    return (first[0] - t0) * 1000.0, (last[0] - t0) * 1000.0


_http = None


async def _priority_ms(cfg: Any, n: int) -> float:
    import httpx

    global _http
    if _http is None:
        _http = httpx.AsyncClient(timeout=cfg.timeout_s)
    headers = {"Authorization": f"Bearer {cfg.api_key}"} if cfg.api_key and cfg.api_key != "EMPTY" else {}
    url = cfg.base_url.rstrip("/") + "/chat/completions"
    t0 = time.perf_counter()
    r = await _http.post(url, json=priority_request(cfg.model, n), headers=headers)
    ms = (time.perf_counter() - t0) * 1000.0
    r.raise_for_status()
    content = r.json()["choices"][0]["message"]["content"]
    if "order" not in json.loads(content):
        raise ValueError(f"bad JSON: {content[:80]}")
    return ms


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--runs", type=int, default=10, help="measured runs per stage (default 10)")
    ap.add_argument("--warmup", type=int, default=1, help="unmeasured warm-up runs (default 1)")
    ap.add_argument("--stages", default=",".join(STAGES), help=f"comma list from: {', '.join(STAGES)}")
    ap.add_argument("--wav", action="append", help="16-bit mono WAV of a spoken command (repeatable)")
    ap.add_argument("--render-tries", type=int, default=5,
                    help="TTS re-renders per command until STT reads it back correctly (default 5)")
    ap.add_argument("--enemies", default="2,4,8", help="enemy counts for the priority stage (default 2,4,8)")
    ap.add_argument("--json", help="also write the results to this JSON file")
    args = ap.parse_args()
    args.enemies = [int(x) for x in args.enemies.split(",") if x.strip()]
    return asyncio.run(run(args))


if __name__ == "__main__":
    sys.exit(main())
