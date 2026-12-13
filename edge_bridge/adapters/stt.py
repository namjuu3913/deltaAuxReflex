"""STT adapter: 16-bit mono WAV -> text over HTTP multipart.

Env: ENABLE_STT, STT_URL, STT_LANGUAGE, STT_MODEL, STT_TIMEOUT_S.

Request  POST STT_URL, multipart field `file` = ptt.wav (+ `language` unless "auto")
         If STT_URL ends with /audio/transcriptions it is treated as OpenAI style and also gets
         `model` and `response_format=json`.
Response JSON {"text": "..."} | {"result": {"text": "..."}} | a JSON string | plain text.
"""

from __future__ import annotations

import json
from pathlib import Path

import httpx

from config import SttSettings

# Classic Whisper hallucinations on near-silent / noise-only audio, per language (locales/*.json).
def _load_hallucinations() -> set[str]:
    out: set[str] = set()
    for f in (Path(__file__).resolve().parent.parent / "locales").glob("*.json"):
        out.update(json.loads(f.read_text(encoding="utf-8")).get("stt_hallucinations", []))
    return out


HALLUCINATIONS = _load_hallucinations()


def extract_text(r: httpx.Response) -> str:
    try:
        d = r.json()
    except ValueError:
        return r.text.strip()
    if isinstance(d, dict):
        if isinstance(d.get("text"), str):
            return d["text"].strip()
        res = d.get("result")
        if isinstance(res, dict) and isinstance(res.get("text"), str):
            return res["text"].strip()
    if isinstance(d, str):
        return d.strip()
    raise ValueError(f"STT response has no text: {str(d)[:200]}")


class HttpStt:
    def __init__(self, cfg: SttSettings, http: httpx.AsyncClient | None = None):
        self.cfg = cfg
        self.enabled = True
        self.min_peak = cfg.min_peak
        self.describe = f"{cfg.url} (language={cfg.language})"
        self._http = http

    async def transcribe(self, wav: bytes) -> str:
        cfg = self.cfg
        if self._http is None:
            self._http = httpx.AsyncClient()
        openai_style = cfg.url.rstrip("/").endswith("/audio/transcriptions")
        data: dict[str, str] = {}
        if cfg.language and cfg.language.lower() != "auto":
            data["language"] = cfg.language
        if openai_style:
            data |= {"model": cfg.model, "response_format": "json"}
        r = await self._http.post(cfg.url, files={"file": ("ptt.wav", wav, "audio/wav")},
                                  data=data, timeout=cfg.timeout_s)
        r.raise_for_status()
        text = extract_text(r)
        return "" if text in HALLUCINATIONS else text


class DisabledStt:
    """ENABLE_STT=false or no STT_URL: voice (PTT) input is ignored, text commands still work."""

    enabled = False
    min_peak = 0

    def __init__(self, reason: str):
        self.describe = f"disabled ({reason})"

    async def transcribe(self, wav: bytes) -> str:
        return ""


def make_stt(cfg: SttSettings | None = None, http: httpx.AsyncClient | None = None):
    cfg = cfg or SttSettings()
    if not cfg.enabled:
        return DisabledStt("ENABLE_STT=false")
    if not cfg.url:
        return DisabledStt("STT_URL not set")
    return HttpStt(cfg, http)
