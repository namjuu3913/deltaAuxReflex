"""Local Edge bridge: PTT voice / text command -> STT -> LLM tool call -> Unity (+ TTS radio).

Backends are pluggable adapters (adapters/): LLM, STT, TTS, Decision. Configure them in the
repo-root .env (see .env.example); ENABLE_STT / ENABLE_TTS / ENABLE_DECISION=false skip a stage cleanly.

Protocol (the Rust EdgeServer must speak the same thing):
  ws://<host>:8765. Text frames = UTF-8 JSON, binary frames = audio.
  Unity -> Edge
    {"type": "TELEMETRY", "gaze_target": "SAM_02", "bci_state": "NORMAL"}
    {"type": "AUDIO_START", "sample_rate": 16000, "channels": 1, "format": "pcm_s16le"}
    <binary PCM16LE mono chunks while PTT is held>
    {"type": "AUDIO_END"}            -> STT -> LLM          ({"type": "AUDIO_CANCEL"} = discard)
    {"type": "ACTION_RESULT", "id": 7, "action": "launch_missile", "ok": false, "reason": "no_target", "detail": "..."}
        (optional reply to a TACTICAL_ACTION; the radio ack waits up to ACTION_RESULT_TIMEOUT_S for it,
         then speaks the ack on ok / missing, or the failure line for `reason`)
  Edge -> Unity
    {"type": "EDGE_CONFIG", "remote_tts_acks": true}      (once, on connect)
    {"type": "TACTICAL_ACTION", "id": 7, "action": "<tool_name>", "params": {...}, "voice_cue": "<cue_key>"}
    {"type": "TTS_START", "id": 1, "sample_rate": 24000, "channels": 1, "format": "pcm_s16le"|"wav", "text": "..."}
    <binary audio chunks of that TTS stream>
    {"type": "TTS_END", "id": 1}

Usage:
  python bridge.py                         # WS server + terminal prompt (text, or "/wav <file>")
  python bridge.py --dry-run               # offline self-test of tool-call parsing/defaults
  python bridge.py --dry-run "fire missile"   # + one live LLM call per text, no WS server
  python bridge.py --test-wav sample.wav   # STT -> LLM -> TTS without mic/Unity; reply saved as WAV

STT hook: any recognized text goes through `process_command(text, ...)`.
"""

from __future__ import annotations

import argparse
import asyncio
import json
import sys
import time
from dataclasses import dataclass, field
from pathlib import Path
from types import SimpleNamespace
from typing import Any, Awaitable, Callable

import audio_utils as au
from adapters import make_decision, make_llm as make_llm_adapter, make_stt, make_tts
from adapters.stt import DisabledStt
from adapters.tts import DisabledTts, synthesize_and_send
from config import DOTENV_FILE, load_settings

# ---------------------------------------------------------------------------
# Config (.env / environment, see config.py and .env.example)
# ---------------------------------------------------------------------------

SETTINGS = load_settings()
WS_HOST = SETTINGS.edge.ws_host
WS_PORT = SETTINGS.edge.ws_port
# How long the radio ack waits for Unity's ACTION_RESULT (Unity answers within a frame).
ACTION_RESULT_TIMEOUT_S = SETTINGS.edge.action_result_timeout_s

DEFAULT_MISSILE_TARGET = "enemy_missile"

# ---------------------------------------------------------------------------
# Tool schemas (OpenAI function-calling format)
# ---------------------------------------------------------------------------

MAP_LAYERS = ["threat", "radar", "terrain", "all"]
FBW_MODES = ["Cruise", "Normal", "Extreme", "Barebone"]
FBW_LAYERS = [1, 2, 3]
CIWS_PRIORITIES = ["missile", "aircraft", "auto"]
MISSILE_TARGETS = ["enemy_missile", "aircraft", "sam", "ground"]

TOOLS: list[dict[str, Any]] = [
    {
        "type": "function",
        "function": {
            "name": "set_tactical_map_layer",
            "description": "Toggle a tactical overlay layer on the cockpit all-around display: threat = RWR warnings, radar = detected enemy radars and their detection range, terrain = terrain grid.",
            "parameters": {
                "type": "object",
                "properties": {
                    "layer": {"type": "string", "enum": MAP_LAYERS},
                    "enabled": {"type": "boolean"},
                },
                "required": ["layer", "enabled"],
            },
        },
    },
    {
        "type": "function",
        "function": {
            "name": "configure_fbw",
            "description": "Change the Fly-By-Wire flight mode and/or AI intervention layer. "
            "Both are optional and independent: pass only what the pilot mentioned.",
            "parameters": {
                "type": "object",
                "properties": {
                    "mode": {"type": "string", "enum": FBW_MODES},
                    "layer": {"type": "integer", "enum": FBW_LAYERS},
                },
                "required": [],
            },
        },
    },
    {
        "type": "function",
        "function": {
            "name": "toggle_ciws",
            "description": "Turn CIWS mode on/off: the AI auto-aims the ship's own vulcan and shoots down "
            "incoming enemy missiles only (never aircraft or ground targets) while the pilot is not firing it.",
            "parameters": {
                "type": "object",
                "properties": {
                    "active": {"type": "boolean"},
                },
                "required": ["active"],
            },
        },
    },
    {
        "type": "function",
        "function": {
            "name": "launch_missile",
            "description": "Launch a guided MISSILE at a target class. If the pilot does not "
            "name a target, use 'enemy_missile'. Missiles only: never use this for flares, "
            "chaff, decoys, countermeasures, bombs, guns/cannons or any other equipment.",
            "parameters": {
                "type": "object",
                "properties": {
                    "target_type": {
                        "type": "string",
                        "enum": MISSILE_TARGETS,
                        "default": DEFAULT_MISSILE_TARGET,
                    },
                },
                "required": ["target_type"],
            },
        },
    },
]


# ---------------------------------------------------------------------------
# State (plain data, passed explicitly)
# ---------------------------------------------------------------------------


@dataclass
class BridgeState:
    clients: set[Any] = field(default_factory=set)
    telemetry: dict[str, Any] = field(default_factory=dict)
    audio: dict[Any, "AudioSession"] = field(default_factory=dict)  # per connection, while PTT held
    tasks: set[asyncio.Task] = field(default_factory=set)  # fire-and-forget work (keeps refs alive)
    tts_lock: asyncio.Lock = field(default_factory=asyncio.Lock)
    next_action_id: int = 0
    last_lang: str = field(default_factory=lambda: DEFAULT_LANG)  # language of the last command (for "say again" when STT hears nothing)
    pending_results: dict[int, asyncio.Future] = field(default_factory=dict)  # action id -> ACTION_RESULT


@dataclass
class AudioSession:
    sample_rate: int = au.PTT_SAMPLE_RATE
    pcm: bytearray = field(default_factory=bytearray)
    overflow: bool = False


Sink = Callable[[dict[str, Any]], Awaitable[int]]
LlmCall = Callable[[list[dict[str, Any]]], Awaitable[Any]]
# speak(text, kind): kind "ack" = fixed tool confirmation, "reply" = LLM / guard radio text.
Speak = Callable[[str, str], None]

MAX_UTTERANCE_S = 30.0
MIN_UTTERANCE_S = 0.25


def spawn(state: BridgeState, coro: Awaitable[Any]) -> asyncio.Task:
    task = asyncio.ensure_future(coro)
    state.tasks.add(task)
    task.add_done_callback(state.tasks.discard)
    return task

# ---------------------------------------------------------------------------
# Pure helpers: context, normalization, voice cues
# ---------------------------------------------------------------------------


# Radio lines and command keywords per language live in locales/<code>.json (en.json, ko.json, ...).
# The reply language follows the command: Hangul -> ko, Latin letters -> en, otherwise RADIO_DEFAULT_LANG.
LOCALES_DIR = Path(__file__).resolve().parent / "locales"


def load_locales(folder: Path = LOCALES_DIR) -> dict[str, dict[str, Any]]:
    out: dict[str, dict[str, Any]] = {}
    for f in sorted(folder.glob("*.json")):
        out[f.stem] = json.loads(f.read_text(encoding="utf-8"))
    if "en" not in out:
        raise RuntimeError(f"missing {folder / 'en.json'}")
    return out


LOCALES = load_locales()
PHRASES: dict[str, dict[str, str]] = {code: loc["phrases"] for code, loc in LOCALES.items()}
DEFAULT_LANG = SETTINGS.edge.default_lang if SETTINGS.edge.default_lang in PHRASES else "en"

NO_DATA_REPLY = PHRASES["en"]["no_data"]
UNSUPPORTED_REPLY = PHRASES["en"]["unsupported"]
REPEAT_REPLY = PHRASES["en"]["repeat"]
LINK_FAIL_REPLY = PHRASES["en"]["link_fail"]
# Fixed lines the LLM may produce in any language -> phrase key (to answer in the pilot's language)
_FIXED_KEYS = ("no_data", "unsupported", "repeat", "roger")


def build_system_prompt() -> str:
    en = PHRASES["en"]
    lines = [
        "You are the tactical assistant AI of a 6-DoF combat mecha. Turn the pilot's voice commands into the provided tool calls.",
        "- If a command maps to a tool, always call the tool and add no explanation. Several actions = several tool calls.",
        "- Only call tools for imperatives that ask for something to happen now (turn on, turn off, fire, launch, switch, show, hide).",
        "- A question is not a command. Never call a tool for a question; answer on the radio only. Past or progressive "
        "questions ('did you fire?', 'is it on?', 'what mode are we in?') ask about something that already happened or "
        f"the current state. Example: 'did you fire the missile?' -> no launch, reply '{en['no_data']}'",
        "- Call a tool only when the meaning of the command exactly matches the tool description. Never substitute "
        "equipment that has no tool (flares, chaff, decoys, guns/cannons, bombs, landing gear, engines, ejection) "
        f"with another tool. Example: 'deploy flares' -> no launch_missile, reply '{en['unsupported']}'",
        "- For launch_missile, if the pilot names no target, target_type must be 'enemy_missile'.",
        "- Deictic words ('that', 'that one', 'him') refer to [current gaze target] "
        "(SAM_xx -> sam, aircraft -> aircraft, ground target -> ground).",
        "- FBW modes: Cruise, Normal, Extreme (free 6-DoF), Barebone (minimal assist). The AI intervention layer is an "
        "integer 1-3. In configure_fbw, mode and layer are independent and optional: pass only what the pilot "
        "mentioned and call it right away, without asking back.",
        "- For anything that is not a tool command, reply with one short radio-style sentence.",
        "- " + LOCALES["en"]["prompt_examples"],
        "- Reply in the pilot's language.",
        "",
        "[Radio reply rules - always follow]",
        "- The only aircraft or battlefield information you have is [current gaze target] and [BCI state] at the end of "
        "the message. You know nothing about fuel, ammo, altitude, speed, damage, enemy positions or counts, "
        "instruments, HUD layout or equipment names.",
        "- You also do not know the current FBW mode, AI layer, CIWS or map layer state, or whether a missile was fired.",
        "- [BCI state] is the pilot's brain-computer interface (EEG) state. It is unrelated to the FBW mode: "
        "BCI NORMAL does not mean FBW mode Normal.",
        "- Never guess or invent information. Do not make up numbers, percentages, positions, directions, or equipment "
        "or feature names.",
        f"- If asked about something you do not know (e.g. a status question), reply exactly: '{en['no_data']}'",
        f"- If the command is unclear, reply exactly: '{en['repeat']}'",
        f"- If asked for an action no tool can do, reply exactly: '{en['unsupported']}'",
        "- If you did not call a tool, never say that an action was carried out.",
        f"- For greetings or radio checks, give only a short reply without information, such as '{en['roger']}'",
    ]
    for code, loc in LOCALES.items():
        if code == "en":
            continue
        ph = loc["phrases"]
        lines.append("")
        lines.append(f"[{loc.get('name', code)} pilots]")
        if loc.get("prompt_examples"):
            lines.append("- " + loc["prompt_examples"])
        lines.append(f"- Fixed lines in {loc.get('name', code)}: no data = '{ph['no_data']}', unclear = '{ph['repeat']}', "
                     f"unsupported = '{ph['unsupported']}', radio check = '{ph['roger']}'.")
    return "\n".join(lines)


SYSTEM_PROMPT = build_system_prompt()


def detect_lang(text: str) -> str:
    """Reply language of a command: any Hangul -> ko (if loaded), Latin letters only -> en, neither -> default."""
    if "ko" in PHRASES and any("\uac00" <= c <= "\ud7a3" or "\u3131" <= c <= "\u318e" for c in text):
        return "ko"
    if any(c.isascii() and c.isalpha() for c in text):
        return "en"
    return DEFAULT_LANG


def phrase(key: str, lang: str = "en", **fmt: Any) -> str:
    table = PHRASES.get(lang, PHRASES["en"])
    return table.get(key, PHRASES["en"].get(key, key)).format(**fmt)


def localize_reply(content: str, lang: str) -> str:
    """LLM sometimes answers a fixed line in the wrong language: swap it for the pilot's language."""
    c = content.replace("**", "").replace("__", "").replace("`", "").strip()  # no markdown on the radio
    content = c
    for key in _FIXED_KEYS:
        if any(c == PHRASES[lg][key] for lg in PHRASES):
            return phrase(key, lang)
    return content


def result_phrase(action: dict[str, Any], result: dict[str, Any] | None, lang: str = "en") -> str:
    """Radio line for one action given Unity's ACTION_RESULT (None = no report -> plain ack)."""
    if result is None or result.get("ok", True):
        return ack_phrase(action, lang)
    reason = str(result.get("reason"))
    table = PHRASES.get(lang, PHRASES["en"])
    for key in (f"fail_{action['action']}_{reason}", f"fail_{reason}"):
        if key in table:
            return table[key]
    return table["fail"]


def ack_phrase(action: dict[str, Any], lang: str = "en") -> str:
    p = action["params"]
    match action["action"]:
        case "launch_missile":
            return phrase(f"msl_{p['target_type']}" if f"msl_{p['target_type']}" in PHRASES["en"] else "msl", lang)
        case "toggle_ciws":
            # CIWS only intercepts incoming missiles (no priority setting)
            return phrase("ciws_on" if p["active"] else "ciws_off", lang)
        case "configure_fbw":
            parts = []
            if p.get("mode"):
                parts.append(phrase("fbw_mode", lang, mode=p["mode"]))
            if p.get("layer"):
                parts.append(phrase("fbw_layer", lang, layer=p["layer"]))
            return (", ".join(parts) + ".") if parts else phrase("fbw", lang)
        case "set_tactical_map_layer":
            layer = p.get("layer")
            name = phrase(f"layer_{layer}" if layer in ("threat", "radar", "terrain", "all") else "layer_other", lang)
            return phrase("map", lang, name=name, state=phrase("map_on" if p.get("enabled") else "map_off", lang))
    return phrase("ack", lang)


def ack_text(
    actions: list[dict[str, Any]], results: list[dict[str, Any] | None] | None = None, lang: str = "en"
) -> str:
    """One radio line for all actions of a turn (deduplicated, in order)."""
    phrases: list[str] = []
    for i, a in enumerate(actions):
        ph = result_phrase(a, results[i] if results else None, lang)
        if ph not in phrases:
            phrases.append(ph)
    return " ".join(phrases)


def is_question(text: str) -> bool:
    """Punctuated question. Relies on STT emitting '?' (Whisper-class models do)."""
    return text.rstrip().endswith(("?", "？"))


# Ordnance/equipment the bridge cannot command. The LLM sometimes maps these onto
# launch_missile ("launch decoy" -> missile); a launch is irreversible, so code decides.
UNSUPPORTED_ORDNANCE = tuple(w.lower() for loc in LOCALES.values() for w in loc.get("unsupported_ordnance", []))
MISSILE_WORDS = tuple(w.lower() for loc in LOCALES.values() for w in loc.get("missile_words", []))


def blocks_missile(text: str) -> bool:
    t = text.lower()
    return any(w in t for w in UNSUPPORTED_ORDNANCE) and not any(w in t for w in MISSILE_WORDS)


def build_user_message(text: str, telemetry: dict[str, Any]) -> str:
    ctx = []
    if telemetry.get("gaze_target"):
        ctx.append(f"[current gaze target: {telemetry['gaze_target']}]")
    if telemetry.get("bci_state"):
        ctx.append(f"[BCI state: {telemetry['bci_state']}]")
    return text if not ctx else f"{text}\n\n" + " ".join(ctx)


def _as_bool(v: Any) -> bool | None:
    if isinstance(v, bool):
        return v
    if isinstance(v, str):
        s = v.strip().lower()
        if s in ("true", "on", "1", "yes"):
            return True
        if s in ("false", "off", "0", "no"):
            return False
    if isinstance(v, (int, float)):
        return bool(v)
    return None


def _as_int(v: Any) -> int | None:
    try:
        return int(v)
    except (TypeError, ValueError):
        return None


def _pick(v: Any, allowed: list[str]) -> str | None:
    """Case-insensitive enum match, returns the canonical spelling."""
    if not isinstance(v, str):
        return None
    lut = {a.lower(): a for a in allowed}
    return lut.get(v.strip().lower())


def _norm_map_layer(p: dict[str, Any]) -> dict[str, Any] | None:
    layer, enabled = _pick(p.get("layer"), MAP_LAYERS), _as_bool(p.get("enabled"))
    if layer is None or enabled is None:
        return None
    return {"layer": layer, "enabled": enabled}


def _norm_fbw(p: dict[str, Any]) -> dict[str, Any] | None:
    out: dict[str, Any] = {}
    mode = _pick(p.get("mode"), FBW_MODES)
    if mode:
        out["mode"] = mode
    layer = _as_int(p.get("layer"))
    if layer in FBW_LAYERS:
        out["layer"] = layer
    return out or None  # nothing valid -> nothing to do


def _norm_ciws(p: dict[str, Any]) -> dict[str, Any] | None:
    active = _as_bool(p.get("active"))
    if active is None:
        return None
    return {"active": active, "priority": _pick(p.get("priority"), CIWS_PRIORITIES) or "auto"}


def _norm_missile(p: dict[str, Any]) -> dict[str, Any] | None:
    # Missing / null / unknown target -> enemy_missile (code-level guarantee).
    return {"target_type": _pick(p.get("target_type"), MISSILE_TARGETS) or DEFAULT_MISSILE_TARGET}


NORMALIZERS: dict[str, Callable[[dict[str, Any]], dict[str, Any] | None]] = {
    "set_tactical_map_layer": _norm_map_layer,
    "configure_fbw": _norm_fbw,
    "toggle_ciws": _norm_ciws,
    "launch_missile": _norm_missile,
}


def voice_cue(action: str, params: dict[str, Any]) -> str:
    match action:
        case "set_tactical_map_layer":
            return f"map_{params['layer']}_{'on' if params['enabled'] else 'off'}"
        case "configure_fbw":
            parts = ["fbw"]
            if "mode" in params:
                parts.append(params["mode"].lower())
            if "layer" in params:
                parts.append(f"layer{params['layer']}")
            return "_".join(parts)
        case "toggle_ciws":
            return f"ciws_{'on' if params['active'] else 'off'}"
        case "launch_missile":
            return f"fox_{params['target_type']}"
    return "ack"


def make_action(name: str, raw_args: str | dict[str, Any] | None) -> dict[str, Any] | None:
    """One tool call -> TACTICAL_ACTION message, or None if unusable."""
    normalize = NORMALIZERS.get(name)
    if normalize is None:
        print(f"[bridge] unknown tool ignored: {name}")
        return None
    if isinstance(raw_args, dict):
        args = raw_args
    else:
        try:
            args = json.loads(raw_args or "{}")
        except json.JSONDecodeError:
            print(f"[bridge] {name}: arguments are not valid JSON: {raw_args!r} -> treated as empty")
            args = {}
        if not isinstance(args, dict):
            args = {}
    params = normalize(args)
    if params is None:
        print(f"[bridge] {name}: required argument missing/invalid, ignored: {args}")
        return None
    return {
        "type": "TACTICAL_ACTION",
        "action": name,
        "params": params,
        "voice_cue": voice_cue(name, params),
    }


def parse_llm_message(msg: Any) -> tuple[list[dict[str, Any]], str | None]:
    """Chat completion message -> (actions, plain text). Single turn, no re-call."""
    actions = []
    for tc in getattr(msg, "tool_calls", None) or []:
        fn = getattr(tc, "function", None)
        if fn is None:
            continue
        action = make_action(fn.name, fn.arguments)
        if action:
            actions.append(action)
    content = (getattr(msg, "content", None) or "").strip() or None
    return actions, content


# ---------------------------------------------------------------------------
# LLM
# ---------------------------------------------------------------------------


def make_llm_call(adapter) -> LlmCall:
    """Bind the game's tool list to an LLM adapter (adapters/llm.py or your own)."""

    async def call(messages: list[dict[str, Any]]) -> Any:
        return await adapter.chat(messages, TOOLS)

    return call


# ---------------------------------------------------------------------------
# Command pipeline (STT entry point)
# ---------------------------------------------------------------------------


async def process_command(
    text: str, *, state: BridgeState, llm: LlmCall, sink: Sink, speak: Speak | None = None
) -> list[dict[str, Any]]:
    """Text command -> LLM (one turn) -> broadcast TACTICAL_ACTIONs (+ radio via `speak`).

    Actions are sent before any TTS work starts; `speak` must only schedule (never await) synthesis.
    """
    text = text.strip()
    if not text:
        return []
    lang = state.last_lang = detect_lang(text)
    messages = [
        {"role": "system", "content": SYSTEM_PROMPT},
        {"role": "user", "content": build_user_message(text, state.telemetry)},
    ]
    try:
        msg = await llm(messages)
    except Exception as e:  # network / server errors must not kill the bridge
        print(f"[bridge] LLM call failed: {type(e).__name__}: {e}")
        if speak:
            speak(phrase("link_fail", lang), "reply")
        return []

    actions, content = parse_llm_message(msg)
    if actions and is_question(text):
        # Hard guard: a question must never fire weapons / flip systems, whatever the LLM did.
        print(f"[bridge] question input -> blocked {len(actions)} tool call(s): {[a['action'] for a in actions]}")
        actions, content = [], content or phrase("no_data", lang)
    if blocks_missile(text) and any(a["action"] == "launch_missile" for a in actions):
        print("[bridge] unsupported ordnance command -> launch_missile blocked")
        actions = [a for a in actions if a["action"] != "launch_missile"]
        if not actions:
            content = phrase("unsupported", lang)
    loop = asyncio.get_running_loop()
    waits: list[asyncio.Future | None] = []
    for action in actions:
        state.next_action_id += 1
        aid = action["id"] = state.next_action_id
        fut = state.pending_results[aid] = loop.create_future()
        n = await sink(action)
        print(f"[sent -> {n} client(s)] {json.dumps(action, ensure_ascii=False)}")
        if n == 0:
            state.pending_results.pop(aid, None)
            fut = None
        waits.append(fut)
    if actions:
        results = await collect_results(state, actions, waits)
        if speak:
            speak(ack_text(actions, results, lang), "ack")
    elif content:
        content = localize_reply(content, lang)
        print(f"[AI radio]: {content}")
        if speak:
            speak(content, "reply")
    return actions


async def collect_results(
    state: BridgeState, actions: list[dict[str, Any]], waits: list[asyncio.Future | None]
) -> list[dict[str, Any] | None]:
    """Wait (bounded, all actions together) for Unity's ACTION_RESULTs. Missing ones -> None."""
    live = [f for f in waits if f is not None]
    if live:
        await asyncio.wait(live, timeout=ACTION_RESULT_TIMEOUT_S)
    results: list[dict[str, Any] | None] = []
    for action, fut in zip(actions, waits):
        state.pending_results.pop(action["id"], None)
        res = fut.result() if fut is not None and fut.done() and not fut.cancelled() else None
        if fut is not None and not fut.done():
            fut.cancel()
        if res is not None:
            tag = "ok" if res.get("ok") else f"failed({res.get('reason')})"
            detail = f" {res['detail']}" if res.get("detail") else ""
            print(f"[result] #{action['id']} {action['action']}: {tag}{detail}")
        results.append(res)
    return results


# ---------------------------------------------------------------------------
# Services: everything one command / utterance needs, wired once
# ---------------------------------------------------------------------------


@dataclass
class Services:
    state: BridgeState
    llm: LlmCall
    sink: Sink
    stt: Any = field(default_factory=lambda: DisabledStt("not wired"))
    tts: Any = field(default_factory=lambda: DisabledTts("not wired"))
    speak: Speak | None = None


def make_llm() -> LlmCall:
    return make_llm_call(make_llm_adapter(SETTINGS.llm))


def make_speaker(
    state: BridgeState,
    tts: Any,
    emit_json: Callable[[dict[str, Any]], Any],
    emit_bytes: Callable[[bytes], Any],
) -> Speak:
    def speak(text: str, kind: str) -> None:
        if not tts.enabled or not text:
            return  # ENABLE_TTS=false: silent radio, Unity still plays local clips for voice_cue
        if kind == "ack" and not tts.remote_acks:
            return  # Unity plays its cached clip for the action's voice_cue
        spawn(state, synthesize_and_send(
            text, tts=tts, emit_json=emit_json, emit_bytes=emit_bytes, lock=state.tts_lock))

    return speak


async def run_text(svc: Services, text: str) -> list[dict[str, Any]]:
    return await process_command(text, state=svc.state, llm=svc.llm, sink=svc.sink, speak=svc.speak)


async def handle_utterance(svc: Services, wav: bytes, *, audio_s: float, peak: int | None) -> list[dict[str, Any]]:
    """PTT audio (WAV bytes) -> STT -> process_command. Logs per-stage latency."""
    if not svc.stt.enabled:
        print(f"[PTT] {audio_s:.1f}s audio ignored: STT {svc.stt.describe}")
        return []
    if audio_s < MIN_UTTERANCE_S:
        print(f"[PTT] {audio_s:.2f}s: too short, ignored")
        return []
    if peak is not None and peak < svc.stt.min_peak:
        print(f"[PTT] {audio_s:.1f}s silence (peak {peak} < {svc.stt.min_peak}), STT skipped")
        return []
    t0 = time.perf_counter()
    try:
        text = await svc.stt.transcribe(wav)
    except Exception as e:
        print(f"[STT] failed: {type(e).__name__}: {e}")
        if svc.speak:
            svc.speak(phrase("repeat", svc.state.last_lang), "reply")
        return []
    t1 = time.perf_counter()
    print(f"[STT text]: {text or '(none)'}   ({audio_s:.1f}s audio, STT {(t1 - t0) * 1000:.0f}ms)")
    if not text:
        if svc.speak:
            svc.speak(phrase("repeat", svc.state.last_lang), "reply")
        return []
    actions = await run_text(svc, text)
    t2 = time.perf_counter()
    print(f"[latency] PTT release -> STT {(t1 - t0) * 1000:.0f}ms -> LLM+send {(t2 - t1) * 1000:.0f}ms "
          f"= {(t2 - t0) * 1000:.0f}ms")
    return actions


async def handle_wav_file(svc: Services, path: str) -> list[dict[str, Any]]:
    data = Path(path).read_bytes()
    info = au.wav_to_pcm(data)
    if info is None:  # not a PCM WAV we can inspect: send as-is, server decides
        return await handle_utterance(svc, data, audio_s=MIN_UTTERANCE_S, peak=None)
    pcm, rate, ch, width = info
    audio_s = len(pcm) / (rate * ch * width)
    peak = au.pcm16_peak(pcm) if width == 2 else None
    print(f"[WAV] {path}: {rate}Hz {ch}ch {width * 8}bit {audio_s:.2f}s")
    return await handle_utterance(svc, data, audio_s=audio_s, peak=peak)


# ---------------------------------------------------------------------------
# WebSocket server
# ---------------------------------------------------------------------------


def make_ws_emitters(state: BridgeState):
    """(sink, emit_json, emit_bytes) that broadcast to every connected Unity client."""
    from websockets.asyncio.server import broadcast

    def emit_json(msg: dict[str, Any]) -> int:
        clients = list(state.clients)
        broadcast(clients, json.dumps(msg, ensure_ascii=False))
        return len(clients)

    def emit_bytes(data: bytes) -> int:
        clients = list(state.clients)
        broadcast(clients, data)
        return len(clients)

    async def sink(action: dict[str, Any]) -> int:
        return emit_json(action)

    return sink, emit_json, emit_bytes


def make_print_sink() -> Sink:
    async def sink(action: dict[str, Any]) -> int:
        return 0

    return sink


def handle_incoming(svc: Services, ws: Any, raw: str | bytes) -> None:
    state = svc.state
    if isinstance(raw, bytes):  # PTT audio chunk
        sess = state.audio.get(ws)
        if sess is None:  # audio without AUDIO_START: assume the default format
            sess = state.audio[ws] = AudioSession()
        if len(sess.pcm) + len(raw) > MAX_UTTERANCE_S * sess.sample_rate * 2:
            if not sess.overflow:
                print(f"[PTT] over {MAX_UTTERANCE_S:.0f}s, dropping the rest of the audio")
            sess.overflow = True
            return
        sess.pcm += raw
        return

    try:
        msg = json.loads(raw)
    except (json.JSONDecodeError, UnicodeDecodeError):
        print(f"[bridge] invalid JSON received: {raw!r:.120}")
        return
    if not isinstance(msg, dict):
        return
    match msg.get("type"):
        case "TELEMETRY":
            changed = {k: v for k, v in msg.items() if k != "type" and state.telemetry.get(k) != v}
            state.telemetry.update({k: v for k, v in msg.items() if k != "type"})
            if changed:
                print(f"[telemetry] {changed}")
        case "AUDIO_START":
            fmt = msg.get("format", "pcm_s16le")
            if fmt != "pcm_s16le" or int(msg.get("channels", 1)) != 1:
                print(f"[PTT] unsupported format {fmt}/{msg.get('channels')}ch, assuming PCM16 mono")
            state.audio[ws] = AudioSession(sample_rate=int(msg.get("sample_rate", au.PTT_SAMPLE_RATE)))
            print("[PTT] receiving")
        case "AUDIO_END":
            sess = state.audio.pop(ws, None)
            if sess is None or not sess.pcm:
                print("[PTT] end signal without audio")
                return
            pcm = bytes(sess.pcm)
            wav = au.pcm_to_wav(pcm, sess.sample_rate)
            spawn(state, handle_utterance(svc, wav, audio_s=len(pcm) / (2 * sess.sample_rate),
                                          peak=au.pcm16_peak(pcm)))
        case "AUDIO_CANCEL":
            state.audio.pop(ws, None)
            print("[PTT] cancelled")
        case "ACTION_RESULT":
            try:
                aid = int(msg.get("id"))
            except (TypeError, ValueError):
                aid = None
            fut = state.pending_results.get(aid) if aid is not None else None
            if fut is not None and not fut.done():
                fut.set_result(msg)  # first report wins
            elif fut is None:
                tag = "ok" if msg.get("ok") else f"failed({msg.get('reason')})"
                print(f"[result] #{aid} {msg.get('action')}: {tag} (arrived late, not reflected on the radio)")
        case other:
            print(f"[bridge] unknown message type={other!r}")


def edge_config(svc: Services) -> dict[str, Any]:
    return {"type": "EDGE_CONFIG", "remote_tts_acks": bool(svc.tts.enabled and svc.tts.remote_acks)}


def make_ws_handler(svc: Services):
    state = svc.state

    async def handler(ws) -> None:
        state.clients.add(ws)
        print(f"[bridge] Unity connected: {ws.remote_address} (total {len(state.clients)})")
        try:
            await ws.send(json.dumps(edge_config(svc)))
            async for raw in ws:
                handle_incoming(svc, ws, raw)
        except Exception as e:
            print(f"[bridge] connection error: {type(e).__name__}: {e}")
        finally:
            state.clients.discard(ws)
            state.audio.pop(ws, None)
            print(f"[bridge] Unity disconnected (total {len(state.clients)})")

    return handler


async def terminal_loop(on_line: Callable[[str], Awaitable[Any]]) -> None:
    print("Type tactical commands (/wav <file> = inject a voice file, quit / Ctrl+C to exit)")
    while True:
        try:
            line = await asyncio.to_thread(input, "> ")
        except (EOFError, KeyboardInterrupt):
            return
        if line.strip().lower() in ("quit", "exit", "q"):
            return
        try:
            await on_line(line)
        except Exception as e:
            print(f"[bridge] processing error: {type(e).__name__}: {e}")


def build_services(state: BridgeState, sink: Sink, emit_json, emit_bytes) -> Services:
    stt, tts = make_stt(SETTINGS.stt), make_tts(SETTINGS.tts)
    return Services(state=state, llm=make_llm(), sink=sink, stt=stt, tts=tts,
                    speak=make_speaker(state, tts, emit_json, emit_bytes))


async def print_endpoints(svc: Services | None = None) -> None:
    print(f"  .env     : {DOTENV_FILE or 'not found (using environment / defaults)'}")
    print(f"  LLM      : {make_llm_adapter(SETTINGS.llm).describe}")
    print(f"  STT      : {(svc.stt if svc else make_stt(SETTINGS.stt)).describe}")
    print(f"  TTS      : {(svc.tts if svc else make_tts(SETTINGS.tts)).describe}")
    decision = make_decision(SETTINGS.decision)
    status = ("online" if await decision.ping() else "no answer") if decision.enabled else ""
    print(f"  DECISION : {decision.describe} {status}".rstrip())


async def run_server() -> None:
    from websockets.asyncio.server import serve

    state = BridgeState()
    sink, emit_json, emit_bytes = make_ws_emitters(state)
    svc = build_services(state, sink, emit_json, emit_bytes)

    async def on_line(line: str) -> None:
        s = line.strip()
        if s.startswith("/wav "):
            await handle_wav_file(svc, s[5:].strip().strip('"'))
        else:
            await run_text(svc, s)

    async with serve(make_ws_handler(svc), WS_HOST, WS_PORT, max_size=4 * 1024 * 1024):
        print(f"[bridge] listening on ws://{WS_HOST}:{WS_PORT}")
        await print_endpoints(svc)
        await terminal_loop(on_line)


# ---------------------------------------------------------------------------
# --test-wav: STT -> LLM -> TTS without mic / Unity
# ---------------------------------------------------------------------------


def make_tts_collector(out_base: Path):
    """emit_json / emit_bytes that write each TTS stream to <out_base>_<id>.wav."""
    streams: dict[int, dict[str, Any]] = {}
    current: list[int] = []

    def emit_json(msg: dict[str, Any]) -> None:
        if msg["type"] == "TTS_START":
            streams[msg["id"]] = {"hdr": msg, "data": bytearray()}
            current[:] = [msg["id"]]
        elif msg["type"] == "TTS_END":
            s = streams.get(msg["id"])
            if s and s["data"]:
                h = s["hdr"]
                path = out_base.with_name(f"{out_base.name}_{h['id']}.wav")
                data = bytes(s["data"]) if h["format"] == "wav" else au.pcm_to_wav(
                    bytes(s["data"]), h["sample_rate"], h["channels"])
                path.write_bytes(data)
                print(f"[TTS saved] {path} ({h['text']!r})")
            current.clear()

    def emit_bytes(data: bytes) -> None:
        if current:
            streams[current[0]]["data"] += data

    return emit_json, emit_bytes


async def run_test_wav(path: str, gaze: str | None, out: str | None) -> int:
    await print_endpoints()
    state = BridgeState(telemetry={"gaze_target": gaze} if gaze else {})
    out_base = Path(out) if out else Path(path).with_suffix("").with_name(Path(path).stem + ".tts_reply")
    emit_json, emit_bytes = make_tts_collector(out_base)
    svc = build_services(state, make_print_sink(), emit_json, emit_bytes)
    await handle_wav_file(svc, path)
    if state.tasks:
        await asyncio.gather(*list(state.tasks), return_exceptions=True)
    return 0


# ---------------------------------------------------------------------------
# --dry-run
# ---------------------------------------------------------------------------


def _fake_msg(*calls: tuple[str, str], content: str | None = None) -> Any:
    tcs = [SimpleNamespace(function=SimpleNamespace(name=n, arguments=a)) for n, a in calls]
    return SimpleNamespace(tool_calls=tcs or None, content=content)


# Korean cases come from locales/ko.json, so the tests run with or without the Korean locale.
_KO_TEST = LOCALES.get("ko", {}).get("self_test", {})
KO_GUARD_CASES: list[tuple[str, list[str]]] = [
    (_KO_TEST[k], want) for k, want in (("decoy", ["toggle_ciws"]), ("ciws_and_flare", ["toggle_ciws"]),
                                        ("missile_not_flare", ["toggle_ciws", "launch_missile"])) if k in _KO_TEST
]
KO_LANG_CASES: list[tuple[str, str]] = [(_KO_TEST["fire"], "ko")] if "fire" in _KO_TEST else []


SELF_TESTS: list[tuple[str, Any, list[dict[str, Any]]]] = [
    ("missile, no target -> enemy_missile",
     _fake_msg(("launch_missile", "{}")),
     [{"action": "launch_missile", "params": {"target_type": "enemy_missile"}}]),
    ("missile, null target -> enemy_missile",
     _fake_msg(("launch_missile", '{"target_type": null}')),
     [{"action": "launch_missile", "params": {"target_type": "enemy_missile"}}]),
    ("missile, broken JSON args -> enemy_missile",
     _fake_msg(("launch_missile", "{target")),
     [{"action": "launch_missile", "params": {"target_type": "enemy_missile"}}]),
    ("missile, explicit sam",
     _fake_msg(("launch_missile", '{"target_type": "SAM"}')),
     [{"action": "launch_missile", "params": {"target_type": "sam"}}]),
    ("ciws on, priority default auto",
     _fake_msg(("toggle_ciws", '{"active": true}')),
     [{"action": "toggle_ciws", "params": {"active": True, "priority": "auto"}}]),
    ("fbw layer as string + mode case",
     _fake_msg(("configure_fbw", '{"mode": "extreme", "layer": "2"}')),
     [{"action": "configure_fbw", "params": {"mode": "Extreme", "layer": 2}}]),
    ("two calls in one turn",
     _fake_msg(("set_tactical_map_layer", '{"layer": "threat", "enabled": false}'),
               ("toggle_ciws", '{"active": false, "priority": "missile"}')),
     [{"action": "set_tactical_map_layer", "params": {"layer": "threat", "enabled": False}},
      {"action": "toggle_ciws", "params": {"active": False, "priority": "missile"}}]),
    ("map layer missing 'enabled' -> dropped",
     _fake_msg(("set_tactical_map_layer", '{"layer": "radar"}')),
     []),
    ("unknown tool -> dropped",
     _fake_msg(("self_destruct", "{}")),
     []),
    ("text only -> radio",
     _fake_msg(content="Copy, standing by."),
     []),
]


async def run_self_tests() -> bool:
    print("=== offline self-test (tool_calls parsing / default values) ===")
    ok_all = True
    for name, msg, expected in SELF_TESTS:
        sent: list[dict[str, Any]] = []

        async def sink(a: dict[str, Any], _s=sent) -> int:
            _s.append(a)
            return 0

        async def llm(_m, _msg=msg) -> Any:
            return _msg

        await process_command("test", state=BridgeState(), llm=llm, sink=sink)
        got = [{"action": a["action"], "params": a["params"]} for a in sent]
        well_formed = all(a["type"] == "TACTICAL_ACTION" and a["voice_cue"] for a in sent)
        ok = got == expected and well_formed
        ok_all &= ok
        print(f"  {'PASS' if ok else 'FAIL'}  {name}" + ("" if ok else f"\n        expected {expected}\n        got      {got}"))

    sent_q: list[dict[str, Any]] = []

    async def q_sink(a: dict[str, Any]) -> int:
        sent_q.append(a)
        return 0

    async def q_llm(_m) -> Any:
        return _fake_msg(("launch_missile", "{}"))

    await process_command("did you fire the missile?", state=BridgeState(), llm=q_llm, sink=q_sink)
    q_ok = sent_q == []
    ok_all &= q_ok
    print(f"  {'PASS' if q_ok else 'FAIL'}  question guard: 'did you fire the missile?' + LLM fires -> blocked")

    async def mix_llm(_m) -> Any:
        return _fake_msg(("toggle_ciws", '{"active": true}'), ("launch_missile", "{}"))

    for text, want in [("launch decoy", ["toggle_ciws"]), ("CIWS on and deploy flares", ["toggle_ciws"]),
                       ("no flares, fire a missile", ["toggle_ciws", "launch_missile"])] + KO_GUARD_CASES:
        sent_q.clear()
        await process_command(text, state=BridgeState(), llm=mix_llm, sink=q_sink)
        got = [a["action"] for a in sent_q]
        g_ok = got == want
        ok_all &= g_ok
        print(f"  {'PASS' if g_ok else 'FAIL'}  ordnance guard: {text!r} -> {got}")

    ctx = build_user_message("shoot that", {"gaze_target": "SAM_02", "bci_state": "NORMAL"})
    ctx_ok = ctx.endswith("[current gaze target: SAM_02] [BCI state: NORMAL]")
    ok_all &= ctx_ok
    print(f"  {'PASS' if ctx_ok else 'FAIL'}  gaze context injection")

    ok_all &= await run_voice_self_tests()
    print(f"=== {'ALL PASS' if ok_all else 'FAILED'} ===")
    return ok_all


async def run_voice_self_tests() -> bool:
    global handle_utterance
    ok_all = True

    def check(name: str, ok: bool, detail: str = "") -> None:
        nonlocal ok_all
        ok_all &= ok
        print(f"  {'PASS' if ok else 'FAIL'}  {name}" + ("" if ok else f"  -> {detail}"))

    def act(name: str, **params: Any) -> dict[str, Any]:
        return {"action": name, "params": params}

    for a, want in [
        (act("launch_missile", target_type="enemy_missile"), "Interceptor missile away."),
        (act("toggle_ciws", active=True, priority="auto"), "CIWS active, missile defense."),
        (act("toggle_ciws", active=True, priority="aircraft"), "CIWS active, missile defense."),   # priority is ignored
        (act("toggle_ciws", active=False, priority="auto"), "CIWS off."),
        (act("configure_fbw", mode="Extreme"), "FBW Extreme."),
        (act("configure_fbw", mode="Normal", layer=3), "FBW Normal, AI layer 3."),
        (act("configure_fbw", layer=2), "AI layer 2."),
        (act("set_tactical_map_layer", layer="threat", enabled=False), "Threat layer off."),
        (act("set_tactical_map_layer", layer="all", enabled=True), "All layer on."),
    ]:
        got = ack_phrase(a)
        check(f"ack {a['action']} {a['params']} -> {want!r}", got == want, got)
    two = ack_text([act("configure_fbw", mode="Normal"), act("configure_fbw", mode="Normal"),
                    act("launch_missile", target_type="sam")])
    check("ack_text dedup + join", two == "FBW Normal. Missile away on SAM site.", two)
    fails = ack_text([act("configure_fbw", layer=2), act("launch_missile", target_type="sam")],
                     [{"ok": False, "reason": "unavailable"}, {"ok": False, "reason": "no_target"}])
    check("result -> per-action failure lines", fails == "FBW not responding. No target, unable to launch.", fails)
    # English: language detection, acks, failures, fixed-line localization
    for txt, want in [("fire missile", "en"), ("CIWS on", "en"), ("3", DEFAULT_LANG)] + KO_LANG_CASES:
        check(f"detect_lang {txt!r} -> {want}", detect_lang(txt) == want, detect_lang(txt))
    for a, want in [
        (act("launch_missile", target_type="sam"), "Missile away on SAM site."),
        (act("toggle_ciws", active=True, priority="aircraft"), "CIWS active, missile defense."),
        (act("configure_fbw", mode="Extreme", layer=3), "FBW Extreme, AI layer 3."),
        (act("set_tactical_map_layer", layer="terrain", enabled=True), "Terrain layer on."),
    ]:
        got = ack_phrase(a, "en")
        check(f"ack(en) {a['action']} {a['params']} -> {want!r}", got == want, got)
    en_fail = ack_text([act("launch_missile", target_type="aircraft")], [{"ok": False, "reason": "empty"}], "en")
    check("failure line (en)", en_fail == "Winchester, no missiles left.", en_fail)
    check("localize fixed line ko->en", "ko" not in PHRASES or localize_reply(PHRASES["ko"]["repeat"], "en") == "Say again.")
    if "ko" in PHRASES:
        check("localize fixed line en->ko", localize_reply(NO_DATA_REPLY, "ko") == PHRASES["ko"]["no_data"])
    check("localize leaves free text", localize_reply("Roger that.", "ko") == "Roger that.")
    check("localize strips markdown", localize_reply("**Unable to confirm, no data.**", "en") == "Unable to confirm, no data.")

    # speak kinds: ack after actions (sent first), reply for content, link-fail on LLM error
    spoken: list[tuple[str, str]] = []
    order: list[str] = []

    def speak(t: str, k: str) -> None:
        spoken.append((k, t))
        order.append("speak")

    async def sink(a: dict[str, Any]) -> int:
        order.append("action")
        return 0

    async def llm_act(_m) -> Any:
        return _fake_msg(("toggle_ciws", '{"active": true}'), ("launch_missile", "{}"))

    async def llm_txt(_m) -> Any:
        return _fake_msg(content="Loud and clear.")

    async def llm_err(_m) -> Any:
        raise ConnectionError("down")

    await process_command("CIWS on and fire a missile", state=BridgeState(), llm=llm_act, sink=sink, speak=speak)
    check("actions sent before TTS scheduled", order == ["action", "action", "speak"], str(order))
    check("tool turn -> one ack line", spoken == [("ack", "CIWS active, missile defense. Interceptor missile away.")], str(spoken))
    spoken.clear()
    await process_command("radio check", state=BridgeState(), llm=llm_txt, sink=sink, speak=speak)
    check("content turn -> reply", spoken == [("reply", "Loud and clear.")], str(spoken))
    spoken.clear()
    await process_command("fire missile", state=BridgeState(), llm=llm_err, sink=sink, speak=speak)
    check("LLM failure -> link-fail radio", spoken == [("reply", LINK_FAIL_REPLY)], str(spoken))

    # USE_REMOTE_TTS=false: acks skipped (Unity local clip), replies still synthesized.
    # ENABLE_TTS=false: nothing synthesized at all, no error.
    class FakeTts:
        enabled, remote_acks, describe = True, False, "fake"

        def __init__(self) -> None:
            self.lines: list[str] = []

        async def stream(self, text: str, on_format, on_chunk) -> None:
            self.lines.append(text)

    fake = FakeTts()
    st = BridgeState()
    sp = make_speaker(st, fake, lambda m: None, lambda b: None)
    sp("Interceptor missile away.", "ack")
    sp(NO_DATA_REPLY, "reply")
    await asyncio.gather(*list(st.tasks))
    check("USE_REMOTE_TTS=false: ack skipped, reply kept", fake.lines == [NO_DATA_REPLY], str(fake.lines))
    st = BridgeState()
    sp = make_speaker(st, DisabledTts("ENABLE_TTS=false"), lambda m: None, lambda b: None)
    sp("Copy.", "ack")
    sp("Say again.", "reply")
    check("ENABLE_TTS=false: nothing scheduled", not st.tasks, str(st.tasks))

    # ENABLE_STT=false: PTT audio ignored without calling any server
    stt_off = Services(state=BridgeState(), llm=llm_err, sink=sink, stt=DisabledStt("ENABLE_STT=false"))
    got = await handle_utterance(stt_off, au.pcm_to_wav(b"\x00\x40" * 16000), audio_s=1.0, peak=16384)
    check("ENABLE_STT=false: utterance skipped", got == [], str(got))

    # PCM <-> WAV round trip and PTT session framing
    pcm = (b"\x00\x10" * 1600) + (b"\x00\xf0" * 1600)  # 0.2 s @16 kHz, peak 4096
    info = au.wav_to_pcm(au.pcm_to_wav(pcm))
    check("pcm_to_wav round trip", info == (pcm, 16000, 1, 2), str(info and info[1:]))
    check("pcm16 peak", au.pcm16_peak(pcm) == 4096, str(au.pcm16_peak(pcm)))

    got_utt: list[tuple[int, float]] = []
    svc = Services(state=BridgeState(), llm=llm_txt, sink=sink)
    real = handle_utterance

    async def fake_utt(_svc, wav: bytes, *, audio_s: float, peak: int | None) -> list:
        got_utt.append((len(au.wav_to_pcm(wav)[0]), round(audio_s, 3)))
        return []

    handle_utterance = fake_utt
    try:
        ws = object()
        handle_incoming(svc, ws, json.dumps({"type": "AUDIO_START", "sample_rate": 16000}))
        for i in range(0, len(pcm), 640):
            handle_incoming(svc, ws, pcm[i:i + 640])
        handle_incoming(svc, ws, json.dumps({"type": "AUDIO_END"}))
        handle_incoming(svc, ws, json.dumps({"type": "AUDIO_START"}))
        handle_incoming(svc, ws, pcm)
        handle_incoming(svc, ws, json.dumps({"type": "AUDIO_CANCEL"}))
        await asyncio.gather(*list(svc.state.tasks))
    finally:
        handle_utterance = real
    check("PTT framing: START + chunks + END -> one utterance, CANCEL dropped",
          got_utt == [(len(pcm), 0.2)] and not svc.state.audio, str(got_utt))
    return ok_all


async def run_dry(texts: list[str], gaze: str | None) -> int:
    ok = await run_self_tests()
    if texts:
        print(f"\n=== live LLM ({make_llm_adapter(SETTINGS.llm).describe}), no WebSocket ===")
        state = BridgeState(telemetry={"gaze_target": gaze} if gaze else {})
        llm = make_llm()
        for t in texts:
            print(f"\n> {t}")
            await process_command(t, state=state, llm=llm, sink=make_print_sink())
    return 0 if ok else 1


def main() -> int:
    ap = argparse.ArgumentParser(description="deltaAuxReflex temporary tactical Edge bridge")
    ap.add_argument("--dry-run", action="store_true",
                    help="No WebSocket server. Run offline parsing self-tests, then send any given texts to the live LLM.")
    ap.add_argument("--test-wav", metavar="WAV",
                    help="No WebSocket server. Run WAV -> STT -> LLM -> TTS once; TTS reply saved next to the WAV.")
    ap.add_argument("--tts-out", metavar="BASE", help="(test-wav) output path base for TTS replies")
    ap.add_argument("--gaze", help="(dry-run / test-wav) simulated gaze_target, e.g. SAM_02")
    ap.add_argument("texts", nargs="*", help="(dry-run) commands to send to the live LLM")
    args = ap.parse_args()

    # Korean logs must not crash on cp949/cp1252 consoles or redirected output.
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")

    try:
        if args.dry_run:
            return asyncio.run(run_dry(args.texts, args.gaze))
        if args.test_wav:
            return asyncio.run(run_test_wav(args.test_wav, args.gaze, args.tts_out))
        asyncio.run(run_server())
    except KeyboardInterrupt:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
