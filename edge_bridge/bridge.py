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
  python bridge.py --dry-run "미사일 발사"   # + one live LLM call per text, no WS server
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

SYSTEM_PROMPT = (
    "너는 6DoF 메카 전투기의 전술 보조 AI다. 조종사의 한국어/영어 음성 명령을 "
    "제공된 툴 호출로 변환한다.\n"
    "- 명령이 툴에 대응하면 반드시 툴을 호출하고 설명은 붙이지 않는다. 여러 동작이면 여러 툴을 호출한다.\n"
    "- 툴은 지금 무언가를 하라는 명령형('켜', '꺼', '쏴', '발사', '바꿔', '~로', '보여줘')일 때만 호출한다.\n"
    "- 질문은 명령이 아니다. 툴을 절대 호출하지 말고 무전으로만 답한다. 특히 과거형·진행형 질문 "
    "('쐈어?', '발사했어?', '켜졌어?', '켜져 있어?', '작동 중이야?', '무슨 모드야?', '뭐야?', '어때?')은 "
    "이미 일어난 일이나 현재 상태를 묻는 것이다. 예: '미사일 쐈어?' → 발사 금지, '확인 불가, 해당 데이터 없음.'\n"
    "- 툴은 명령의 뜻이 툴 설명과 정확히 일치할 때만 호출한다. 툴 목록에 없는 무장·장비"
    "(플레어, 채프, 디코이, 기총·기관포, 폭탄, 착륙 기어, 엔진, 사출 등)를 다른 툴로 대체하지 않는다. "
    "예: '플레어 뿌려' → launch_missile 금지, 지원 불가 응답.\n"
    "- launch_missile 에서 조종사가 타겟을 명시하지 않으면 target_type 은 반드시 'enemy_missile'.\n"
    "- '저거', '저놈' 같은 지시어는 [현재 시선 타겟] 컨텍스트로 해석한다 "
    "(예: SAM_xx → sam, 항공기 → aircraft, 지상 목표 → ground).\n"
    "- FBW 모드: Cruise(순항), Normal(일반), Extreme(익스트림/자유 6DoF), Barebone(최소 보조). "
    "AI 개입 레이어는 1~3 정수. configure_fbw 의 mode 와 layer 는 서로 독립된 선택값이다: "
    "조종사가 언급한 것만 넣고, 하나만 말해도 되묻지 말고 바로 호출한다.\n"
    "- 툴에 대응하지 않는 말에는 짧은 무전체 한 문장으로만 답한다.\n"
    "- 영어 명령도 같은 규칙이다. 명령형 예: 'fire missile', 'launch on the SAM', 'CIWS on', "
    "'switch to extreme mode', 'AI layer 3', 'show terrain layer', 'hide threats'. "
    "질문 예(툴 금지): 'did you fire?', 'is CIWS on?', 'what mode are we in?'.\n"
    "- 조종사가 영어로 말하면 무전 응답도 영어로 한다. 고정 문구의 영어판: "
    "'Unable to confirm, no data.' / 'Say again.' / "
    "'Negative. Supported: tactical map layers, FBW, CIWS, missiles.' / 'Loud and clear.'\n"
    "\n"
    "[무전 응답 규칙 — 반드시 지킨다]\n"
    "- 네가 아는 기체·전장 정보는 메시지 끝의 [현재 시선 타겟], [BCI 상태] 뿐이다. "
    "그 밖의 연료, 탄약, 고도, 속도, 손상, 적 위치·수, 계기·HUD 배치, 장비 이름은 전혀 모른다.\n"
    "- 현재 FBW 모드, AI 개입 레이어, CIWS·지도 레이어 상태, 미사일 발사 여부도 모른다.\n"
    "- [BCI 상태]는 조종사의 뇌-컴퓨터 인터페이스(뇌파) 상태다. FBW 모드와 무관하다: "
    "BCI 값이 NORMAL 이어도 FBW 모드를 Normal 이라고 말하지 않는다.\n"
    "- 모르는 정보는 추측하거나 지어내지 않는다. 숫자, 퍼센트, 위치, 방향, 장비·기능 이름을 만들어 말하지 않는다.\n"
    "- 상태 질문처럼 모르는 것을 물으면 정확히 이렇게 답한다: '확인 불가, 해당 데이터 없음.'\n"
    "- 명령이 불분명하면 정확히 이렇게 답한다: '재송신 바람.'\n"
    "- 툴로 할 수 없는 동작을 요청받으면 정확히 이렇게 답한다: "
    "'불가. 지원 기능: 전술 지도 레이어, FBW, CIWS, 미사일.'\n"
    "- 툴을 호출하지 않았다면 동작을 실행했다고 말하지 않는다.\n"
    "- 인사·교신 확인에는 '수신 양호.'처럼 정보가 없는 짧은 응답만 한다."
)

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


# Radio lines per language. The reply language follows the command: Hangul -> ko, otherwise en.
PHRASES: dict[str, dict[str, str]] = {
    "ko": {
        "no_data": "확인 불가, 해당 데이터 없음.",
        "unsupported": "불가. 지원 기능: 전술 지도 레이어, FBW, CIWS, 미사일.",
        "repeat": "재송신 바람.",
        "link_fail": "AI 링크 불량, 재송신 바람.",
        "roger": "수신 양호.",
        "msl_enemy_missile": "요격 미사일 발사.",
        "msl_aircraft": "대공 미사일 발사.",
        "msl_sam": "SAM 타격, 미사일 발사.",
        "msl_ground": "지상 타격, 미사일 발사.",
        "msl": "미사일 발사.",
        "ciws_off": "CIWS 정지.",
        "ciws_on": "CIWS 가동, 미사일 요격.",
        "fbw_mode": "FBW {mode}",
        "fbw_layer": "AI 개입 레이어 {layer}",
        "fbw": "FBW 설정 변경.",
        "map": "{name} 레이어 {state}.",
        "map_on": "표시", "map_off": "해제",
        "layer_threat": "위협", "layer_radar": "레이더", "layer_terrain": "지형", "layer_all": "전체",
        "layer_other": "전술",
        "fail_no_target": "표적 없음, 미사일 발사 불가.",
        "fail_empty": "미사일 소진.",
        "fail_reloading": "발사대 재장전 중.",
        "fail_unavailable": "시스템 응답 없음.",
        "fail_invalid": "재송신 바람.",
        "fail_launch_missile_unavailable": "무장 시스템 응답 없음.",
        "fail_toggle_ciws_unavailable": "CIWS 응답 없음.",
        "fail_configure_fbw_unavailable": "FBW 응답 없음.",
        "fail_set_tactical_map_layer_unavailable": "전술 지도 응답 없음.",
        "fail": "실행 불가.",
        "ack": "수신.",
    },
    "en": {
        "no_data": "Unable to confirm, no data.",
        "unsupported": "Negative. Supported: tactical map layers, FBW, CIWS, missiles.",
        "repeat": "Say again.",
        "link_fail": "AI link degraded, say again.",
        "roger": "Loud and clear.",
        "msl_enemy_missile": "Interceptor missile away.",
        "msl_aircraft": "Fox, missile away on air target.",
        "msl_sam": "Missile away on SAM site.",
        "msl_ground": "Missile away on ground target.",
        "msl": "Missile away.",
        "ciws_off": "CIWS off.",
        "ciws_on": "CIWS active, missile defense.",
        "fbw_mode": "FBW {mode}",
        "fbw_layer": "AI layer {layer}",
        "fbw": "FBW settings changed.",
        "map": "{name} layer {state}.",
        "map_on": "on", "map_off": "off",
        "layer_threat": "Threat", "layer_radar": "Radar", "layer_terrain": "Terrain", "layer_all": "All",
        "layer_other": "Tactical",
        "fail_no_target": "No target, unable to launch.",
        "fail_empty": "Winchester, no missiles left.",
        "fail_reloading": "Launcher reloading.",
        "fail_unavailable": "System not responding.",
        "fail_invalid": "Say again.",
        "fail_launch_missile_unavailable": "Weapons not responding.",
        "fail_toggle_ciws_unavailable": "CIWS not responding.",
        "fail_configure_fbw_unavailable": "FBW not responding.",
        "fail_set_tactical_map_layer_unavailable": "Tactical map not responding.",
        "fail": "Unable.",
        "ack": "Copy.",
    },
}
DEFAULT_LANG = SETTINGS.edge.default_lang if SETTINGS.edge.default_lang in PHRASES else "en"

# Korean names kept for callers / tests
NO_DATA_REPLY = PHRASES["ko"]["no_data"]
UNSUPPORTED_REPLY = PHRASES["ko"]["unsupported"]
REPEAT_REPLY = PHRASES["ko"]["repeat"]
LINK_FAIL_REPLY = PHRASES["ko"]["link_fail"]
# Fixed lines the LLM may produce in either language -> phrase key (to answer in the pilot's language)
_FIXED_KEYS = ("no_data", "unsupported", "repeat", "roger")


def detect_lang(text: str) -> str:
    """Reply language of a command: any Hangul -> ko, Latin letters only -> en, neither -> default."""
    if any("\uac00" <= c <= "\ud7a3" or "\u3131" <= c <= "\u318e" for c in text):
        return "ko"
    if any(c.isascii() and c.isalpha() for c in text):
        return "en"
    return DEFAULT_LANG


def phrase(key: str, lang: str = "ko", **fmt: Any) -> str:
    table = PHRASES.get(lang, PHRASES["ko"])
    return table.get(key, PHRASES["ko"].get(key, key)).format(**fmt)


def localize_reply(content: str, lang: str) -> str:
    """LLM sometimes answers a fixed line in the wrong language: swap it for the pilot's language."""
    c = content.replace("**", "").replace("__", "").replace("`", "").strip()  # no markdown on the radio
    content = c
    for key in _FIXED_KEYS:
        if any(c == PHRASES[lg][key] for lg in PHRASES):
            return phrase(key, lang)
    return content


def result_phrase(action: dict[str, Any], result: dict[str, Any] | None, lang: str = "ko") -> str:
    """Radio line for one action given Unity's ACTION_RESULT (None = no report -> plain ack)."""
    if result is None or result.get("ok", True):
        return ack_phrase(action, lang)
    reason = str(result.get("reason"))
    table = PHRASES.get(lang, PHRASES["ko"])
    for key in (f"fail_{action['action']}_{reason}", f"fail_{reason}"):
        if key in table:
            return table[key]
    return table["fail"]


def ack_phrase(action: dict[str, Any], lang: str = "ko") -> str:
    p = action["params"]
    match action["action"]:
        case "launch_missile":
            return phrase(f"msl_{p['target_type']}" if f"msl_{p['target_type']}" in PHRASES["ko"] else "msl", lang)
        case "toggle_ciws":
            # CIWS는 날아오는 미사일만 요격 (우선순위 없음)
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
    actions: list[dict[str, Any]], results: list[dict[str, Any] | None] | None = None, lang: str = "ko"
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
# launch_missile ("디코이 발사" -> missile); a launch is irreversible, so code decides.
UNSUPPORTED_ORDNANCE = (
    "플레어", "채프", "디코이", "기만", "기관포", "기총", "폭탄", "로켓", "어뢰", "착륙", "기어", "사출",
    "flare", "chaff", "decoy", "countermeasure", "bomb", "cannon", "rocket", "torpedo", "gear", "eject",
)
MISSILE_WORDS = ("미사일", "missile", "fox")


def blocks_missile(text: str) -> bool:
    t = text.lower()
    return any(w in t for w in UNSUPPORTED_ORDNANCE) and not any(w in t for w in MISSILE_WORDS)


def build_user_message(text: str, telemetry: dict[str, Any]) -> str:
    ctx = []
    if telemetry.get("gaze_target"):
        ctx.append(f"[현재 시선 타겟: {telemetry['gaze_target']}]")
    if telemetry.get("bci_state"):
        ctx.append(f"[BCI 상태: {telemetry['bci_state']}]")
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
        print(f"[bridge] 알 수 없는 툴 무시: {name}")
        return None
    if isinstance(raw_args, dict):
        args = raw_args
    else:
        try:
            args = json.loads(raw_args or "{}")
        except json.JSONDecodeError:
            print(f"[bridge] {name} 인자 JSON 파싱 실패: {raw_args!r} -> 빈 인자로 처리")
            args = {}
        if not isinstance(args, dict):
            args = {}
    params = normalize(args)
    if params is None:
        print(f"[bridge] {name} 필수 인자 누락/불량, 무시: {args}")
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
        print(f"[bridge] LLM 호출 실패: {type(e).__name__}: {e}")
        if speak:
            speak(phrase("link_fail", lang), "reply")
        return []

    actions, content = parse_llm_message(msg)
    if actions and is_question(text):
        # Hard guard: a question must never fire weapons / flip systems, whatever the LLM did.
        print(f"[bridge] 질문 입력 -> 툴 호출 {len(actions)}건 차단: {[a['action'] for a in actions]}")
        actions, content = [], content or phrase("no_data", lang)
    if blocks_missile(text) and any(a["action"] == "launch_missile" for a in actions):
        print("[bridge] 미지원 무장 명령 -> launch_missile 차단")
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
        print(f"[송신 -> {n} client(s)] {json.dumps(action, ensure_ascii=False)}")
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
        print(f"[AI 무전]: {content}")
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
            tag = "성공" if res.get("ok") else f"실패({res.get('reason')})"
            detail = f" {res['detail']}" if res.get("detail") else ""
            print(f"[결과] #{action['id']} {action['action']}: {tag}{detail}")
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
        print(f"[STT] 실패: {type(e).__name__}: {e}")
        if svc.speak:
            svc.speak(phrase("repeat", svc.state.last_lang), "reply")
        return []
    t1 = time.perf_counter()
    print(f"[STT 인식]: {text or '(없음)'}   ({audio_s:.1f}s 음성, STT {(t1 - t0) * 1000:.0f}ms)")
    if not text:
        if svc.speak:
            svc.speak(phrase("repeat", svc.state.last_lang), "reply")
        return []
    actions = await run_text(svc, text)
    t2 = time.perf_counter()
    print(f"[지연] PTT 해제 -> STT {(t1 - t0) * 1000:.0f}ms -> LLM+송신 {(t2 - t1) * 1000:.0f}ms "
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
                print(f"[PTT] {MAX_UTTERANCE_S:.0f}s 초과, 이후 오디오 버림")
            sess.overflow = True
            return
        sess.pcm += raw
        return

    try:
        msg = json.loads(raw)
    except (json.JSONDecodeError, UnicodeDecodeError):
        print(f"[bridge] 잘못된 JSON 수신: {raw!r:.120}")
        return
    if not isinstance(msg, dict):
        return
    match msg.get("type"):
        case "TELEMETRY":
            changed = {k: v for k, v in msg.items() if k != "type" and state.telemetry.get(k) != v}
            state.telemetry.update({k: v for k, v in msg.items() if k != "type"})
            if changed:
                print(f"[텔레메트리] {changed}")
        case "AUDIO_START":
            fmt = msg.get("format", "pcm_s16le")
            if fmt != "pcm_s16le" or int(msg.get("channels", 1)) != 1:
                print(f"[PTT] 미지원 포맷 {fmt}/{msg.get('channels')}ch, PCM16 mono 로 가정")
            state.audio[ws] = AudioSession(sample_rate=int(msg.get("sample_rate", au.PTT_SAMPLE_RATE)))
            print("[PTT] 수신 시작")
        case "AUDIO_END":
            sess = state.audio.pop(ws, None)
            if sess is None or not sess.pcm:
                print("[PTT] 종료 신호, 오디오 없음")
                return
            pcm = bytes(sess.pcm)
            wav = au.pcm_to_wav(pcm, sess.sample_rate)
            spawn(state, handle_utterance(svc, wav, audio_s=len(pcm) / (2 * sess.sample_rate),
                                          peak=au.pcm16_peak(pcm)))
        case "AUDIO_CANCEL":
            state.audio.pop(ws, None)
            print("[PTT] 취소")
        case "ACTION_RESULT":
            try:
                aid = int(msg.get("id"))
            except (TypeError, ValueError):
                aid = None
            fut = state.pending_results.get(aid) if aid is not None else None
            if fut is not None and not fut.done():
                fut.set_result(msg)  # first report wins
            elif fut is None:
                tag = "성공" if msg.get("ok") else f"실패({msg.get('reason')})"
                print(f"[결과] #{aid} {msg.get('action')}: {tag} (늦게 도착, 무전 반영 안 됨)")
        case other:
            print(f"[bridge] 알 수 없는 메시지 type={other!r}")


def edge_config(svc: Services) -> dict[str, Any]:
    return {"type": "EDGE_CONFIG", "remote_tts_acks": bool(svc.tts.enabled and svc.tts.remote_acks)}


def make_ws_handler(svc: Services):
    state = svc.state

    async def handler(ws) -> None:
        state.clients.add(ws)
        print(f"[bridge] Unity 연결: {ws.remote_address} (총 {len(state.clients)})")
        try:
            await ws.send(json.dumps(edge_config(svc)))
            async for raw in ws:
                handle_incoming(svc, ws, raw)
        except Exception as e:
            print(f"[bridge] 연결 오류: {type(e).__name__}: {e}")
        finally:
            state.clients.discard(ws)
            state.audio.pop(ws, None)
            print(f"[bridge] Unity 연결 종료 (총 {len(state.clients)})")

    return handler


async def terminal_loop(on_line: Callable[[str], Awaitable[Any]]) -> None:
    print("전술 명령 입력 (/wav <파일> = 음성 파일 주입, 종료: quit / Ctrl+C)")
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
            print(f"[bridge] 처리 오류: {type(e).__name__}: {e}")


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
        print(f"[bridge] ws://{WS_HOST}:{WS_PORT} 대기 중")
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
                print(f"[TTS 저장] {path} ({h['text']!r})")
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
     _fake_msg(content="확인, 대기한다."),
     []),
]


async def run_self_tests() -> bool:
    print("=== offline self-test (tool_calls 파싱 / 기본값 보정) ===")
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

    await process_command("미사일 쐈어?", state=BridgeState(), llm=q_llm, sink=q_sink)
    q_ok = sent_q == []
    ok_all &= q_ok
    print(f"  {'PASS' if q_ok else 'FAIL'}  question guard: '미사일 쐈어?' + LLM fires -> blocked")

    async def mix_llm(_m) -> Any:
        return _fake_msg(("toggle_ciws", '{"active": true}'), ("launch_missile", "{}"))

    for text, want in [("디코이 발사", ["toggle_ciws"]), ("CIWS 켜고 플레어 뿌려", ["toggle_ciws"]),
                       ("플레어 말고 미사일 쏴", ["toggle_ciws", "launch_missile"])]:
        sent_q.clear()
        await process_command(text, state=BridgeState(), llm=mix_llm, sink=q_sink)
        got = [a["action"] for a in sent_q]
        g_ok = got == want
        ok_all &= g_ok
        print(f"  {'PASS' if g_ok else 'FAIL'}  ordnance guard: {text!r} -> {got}")

    ctx = build_user_message("저거 쏴", {"gaze_target": "SAM_02", "bci_state": "NORMAL"})
    ctx_ok = ctx.endswith("[현재 시선 타겟: SAM_02] [BCI 상태: NORMAL]")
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
        (act("launch_missile", target_type="enemy_missile"), "요격 미사일 발사."),
        (act("toggle_ciws", active=True, priority="auto"), "CIWS 가동, 미사일 요격."),
        (act("toggle_ciws", active=True, priority="aircraft"), "CIWS 가동, 미사일 요격."),   # 우선순위 무시
        (act("toggle_ciws", active=False, priority="auto"), "CIWS 정지."),
        (act("configure_fbw", mode="Extreme"), "FBW Extreme."),
        (act("configure_fbw", mode="Normal", layer=3), "FBW Normal, AI 개입 레이어 3."),
        (act("configure_fbw", layer=2), "AI 개입 레이어 2."),
        (act("set_tactical_map_layer", layer="threat", enabled=False), "위협 레이어 해제."),
        (act("set_tactical_map_layer", layer="all", enabled=True), "전체 레이어 표시."),
    ]:
        got = ack_phrase(a)
        check(f"ack {a['action']} {a['params']} -> {want!r}", got == want, got)
    two = ack_text([act("configure_fbw", mode="Normal"), act("configure_fbw", mode="Normal"),
                    act("launch_missile", target_type="sam")])
    check("ack_text dedup + join", two == "FBW Normal. SAM 타격, 미사일 발사.", two)
    fails = ack_text([act("configure_fbw", layer=2), act("launch_missile", target_type="sam")],
                     [{"ok": False, "reason": "unavailable"}, {"ok": False, "reason": "no_target"}])
    check("result -> per-action failure lines", fails == "FBW 응답 없음. 표적 없음, 미사일 발사 불가.", fails)
    # English: language detection, acks, failures, fixed-line localization
    for txt, want in [("미사일 발사", "ko"), ("fire missile", "en"), ("CIWS 켜", "ko"), ("CIWS on", "en"), ("3", DEFAULT_LANG)]:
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
    check("localize fixed line ko->en", localize_reply("재송신 바람.", "en") == "Say again.")
    check("localize fixed line en->ko", localize_reply("Unable to confirm, no data.", "ko") == NO_DATA_REPLY)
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
        return _fake_msg(content="수신 양호.")

    async def llm_err(_m) -> Any:
        raise ConnectionError("down")

    await process_command("CIWS 켜고 미사일 쏴", state=BridgeState(), llm=llm_act, sink=sink, speak=speak)
    check("actions sent before TTS scheduled", order == ["action", "action", "speak"], str(order))
    check("tool turn -> one ack line", spoken == [("ack", "CIWS 가동, 미사일 요격. 요격 미사일 발사.")], str(spoken))
    spoken.clear()
    await process_command("교신 확인", state=BridgeState(), llm=llm_txt, sink=sink, speak=speak)
    check("content turn -> reply", spoken == [("reply", "수신 양호.")], str(spoken))
    spoken.clear()
    await process_command("미사일 쏴", state=BridgeState(), llm=llm_err, sink=sink, speak=speak)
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
    sp("요격 미사일 발사.", "ack")
    sp("확인 불가, 해당 데이터 없음.", "reply")
    await asyncio.gather(*list(st.tasks))
    check("USE_REMOTE_TTS=false: ack skipped, reply kept", fake.lines == ["확인 불가, 해당 데이터 없음."], str(fake.lines))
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
