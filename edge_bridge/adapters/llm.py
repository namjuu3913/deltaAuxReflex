"""LLM adapter: any OpenAI-compatible Chat Completions server with tool calling.

Env: LLM_BASE_URL (e.g. http://127.0.0.1:30000/v1), LLM_MODEL, LLM_API_KEY (optional),
     LLM_TEMPERATURE, LLM_TIMEOUT_S, LLM_ENABLE_THINKING, LLM_SEND_TEMPLATE_KWARGS.
"""

from __future__ import annotations

from typing import Any

from config import LlmSettings


class OpenAICompatLlm:
    def __init__(self, cfg: LlmSettings):
        from openai import AsyncOpenAI  # imported here so offline tests do not need the package

        self.cfg = cfg
        self.enabled = True
        self.describe = f"{cfg.model} @ {cfg.base_url} (thinking={'on' if cfg.enable_thinking else 'off'})"
        self._client = AsyncOpenAI(base_url=cfg.base_url, api_key=cfg.api_key or "EMPTY",
                                   timeout=cfg.timeout_s, max_retries=0)

    async def chat(self, messages: list[dict[str, Any]], tools: list[dict[str, Any]]) -> Any:
        extra = ({"chat_template_kwargs": {"enable_thinking": self.cfg.enable_thinking}}
                 if self.cfg.send_template_kwargs else None)
        resp = await self._client.chat.completions.create(
            model=self.cfg.model,
            messages=messages,
            tools=tools,
            tool_choice="auto",
            temperature=self.cfg.temperature,
            extra_body=extra,
        )
        return resp.choices[0].message


class UnconfiguredLlm:
    """LLM_BASE_URL / LLM_MODEL missing: every command fails softly ("link degraded" radio)."""

    enabled = False
    describe = "not configured (set LLM_BASE_URL and LLM_MODEL)"

    async def chat(self, messages: list[dict[str, Any]], tools: list[dict[str, Any]]) -> Any:
        raise ConnectionError("LLM not configured")


def make_llm(cfg: LlmSettings | None = None):
    cfg = cfg or LlmSettings()
    return OpenAICompatLlm(cfg) if cfg.configured else UnconfiguredLlm()
