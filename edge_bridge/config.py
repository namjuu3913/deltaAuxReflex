"""Settings for the Edge bridge, read from the environment and the repo-root `.env`.

No third-party dependency: a tiny .env parser is built in. Real environment variables always win
over the file, so `LLM_MODEL=foo python bridge.py` works as expected.

Every endpoint is "bring your own backend":
  LLM       OpenAI-compatible Chat Completions (vLLM, SGLang, llama.cpp server, Ollama, OpenAI, ...)
  DECISION  OpenDecider flight_server UDP protocol (see OpenDecider/flight_server/server.py)
  STT/TTS   the custom HTTP / WebSocket speech servers described in README.md
"""

from __future__ import annotations

import os
from dataclasses import dataclass, field
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parent.parent
_TRUE = ("1", "true", "yes", "on")
_FALSE = ("0", "false", "no", "off")


def load_dotenv(path: Path | None = None, *, override: bool = False) -> Path | None:
    """Load KEY=VALUE lines into os.environ (existing variables are kept unless override=True).

    Search order when `path` is None: $DOTENV_PATH, <repo>/.env, <cwd>/.env. Returns the file used.
    """
    candidates = [Path(path)] if path else [
        Path(p) for p in (os.environ.get("DOTENV_PATH"), REPO_ROOT / ".env", Path.cwd() / ".env") if p
    ]
    for p in candidates:
        if not p.is_file():
            continue
        for raw in p.read_text(encoding="utf-8").splitlines():
            line = raw.strip()
            if not line or line.startswith("#"):
                continue
            if line.startswith("export "):
                line = line[7:].lstrip()
            key, sep, val = line.partition("=")
            if not sep or not key.strip():
                continue
            key, val = key.strip(), val.strip()
            if val.startswith("#"):
                val = ""  # "KEY=   # comment" = empty value
            elif len(val) >= 2 and val[0] in "\"'" and val[-1] == val[0]:
                val = val[1:-1]
            elif " #" in val:
                val = val.split(" #", 1)[0].rstrip()
            if override or key not in os.environ:
                os.environ[key] = val
        return p
    return None


DOTENV_FILE = load_dotenv()


def env_str(name: str, default: str = "") -> str:
    v = os.environ.get(name)
    return default if v is None or v.strip() == "" else v.strip()


def env_bool(name: str, default: bool) -> bool:
    v = os.environ.get(name, "").strip().lower()
    if v in _TRUE:
        return True
    if v in _FALSE:
        return False
    return default


def env_float(name: str, default: float) -> float:
    try:
        return float(env_str(name, str(default)))
    except ValueError:
        return default


def env_int(name: str, default: int) -> int:
    try:
        return int(env_str(name, str(default)))
    except ValueError:
        return default


def _env(fn, name: str, *default):
    """Dataclass field whose default is read from the environment at construction time."""
    return field(default_factory=lambda: fn(name, *default))


@dataclass(frozen=True)
class LlmSettings:
    base_url: str = _env(env_str, "LLM_BASE_URL")
    api_key: str = _env(env_str, "LLM_API_KEY", "EMPTY")
    model: str = _env(env_str, "LLM_MODEL")
    temperature: float = _env(env_float, "LLM_TEMPERATURE", 0.1)
    timeout_s: float = _env(env_float, "LLM_TIMEOUT_S", 10.0)
    # Qwen-style chat templates reason by default; off = lower latency. Sent as chat_template_kwargs,
    # which some hosted APIs reject: set LLM_SEND_TEMPLATE_KWARGS=false for those.
    enable_thinking: bool = _env(env_bool, "LLM_ENABLE_THINKING", False)
    send_template_kwargs: bool = _env(env_bool, "LLM_SEND_TEMPLATE_KWARGS", True)

    @property
    def configured(self) -> bool:
        return bool(self.base_url and self.model)


@dataclass(frozen=True)
class DecisionSettings:
    enabled: bool = _env(env_bool, "ENABLE_DECISION", True)
    base_url: str = _env(env_str, "DECISION_BASE_URL", "udp://127.0.0.1:4300")
    api_key: str = _env(env_str, "DECISION_API_KEY")    # reserved: the reference UDP server ignores it
    model: str = _env(env_str, "DECISION_MODEL")
    timeout_s: float = _env(env_float, "DECISION_TIMEOUT_S", 0.5)


@dataclass(frozen=True)
class SttSettings:
    enabled: bool = _env(env_bool, "ENABLE_STT", True)
    url: str = _env(env_str, "STT_URL")
    language: str = _env(env_str, "STT_LANGUAGE", "auto")   # "auto" = server detects; "ko" / "en" = force
    model: str = _env(env_str, "STT_MODEL", "whisper-1")    # only sent to OpenAI-style endpoints
    timeout_s: float = _env(env_float, "STT_TIMEOUT_S", 15.0)
    min_peak: int = _env(env_int, "STT_MIN_PEAK", 600)      # int16 peak; below = silence, STT skipped


@dataclass(frozen=True)
class TtsSettings:
    enabled: bool = _env(env_bool, "ENABLE_TTS", True)
    url: str = _env(env_str, "TTS_URL")
    language: str = _env(env_str, "TTS_LANGUAGE")   # empty = not sent (server default)
    speaker: str = _env(env_str, "TTS_SPEAKER")     # empty = not sent (server default voice)
    instruct: str = _env(env_str, "TTS_INSTRUCT")   # optional style prompt
    extra: str = _env(env_str, "TTS_EXTRA")         # JSON object merged into every request
    # false: tool acknowledgements are not synthesized; Unity plays its local clip for voice_cue instead.
    remote_acks: bool = _env(env_bool, "USE_REMOTE_TTS", True)
    first_audio_timeout_s: float = _env(env_float, "TTS_FIRST_AUDIO_TIMEOUT_S", 8.0)
    idle_end_s: float = _env(env_float, "TTS_IDLE_END_S", 0.8)
    http_pcm_rate: int = _env(env_int, "TTS_HTTP_PCM_RATE", 24000)


@dataclass(frozen=True)
class EdgeSettings:
    ws_host: str = _env(env_str, "EDGE_WS_HOST", "127.0.0.1")
    ws_port: int = _env(env_int, "EDGE_WS_PORT", 8765)
    action_result_timeout_s: float = _env(env_float, "ACTION_RESULT_TIMEOUT_S", 0.5)
    default_lang: str = _env(env_str, "RADIO_DEFAULT_LANG", "en")


@dataclass(frozen=True)
class Settings:
    llm: LlmSettings = field(default_factory=LlmSettings)
    decision: DecisionSettings = field(default_factory=DecisionSettings)
    stt: SttSettings = field(default_factory=SttSettings)
    tts: TtsSettings = field(default_factory=TtsSettings)
    edge: EdgeSettings = field(default_factory=EdgeSettings)


def load_settings() -> Settings:
    """Snapshot of the current environment (call again after changing os.environ)."""
    return Settings()
