"""Model layer: OpenAI-compatible chat.completions with tool calling."""
from __future__ import annotations

import json
from typing import Any, Callable

from .config import Settings
from .i18n import t


class LLMError(RuntimeError):
    pass


class LLM:
    def __init__(self, settings: Settings):
        self.lang = settings.ui_lang()
        if not settings.api_key:
            raise LLMError(t("err_no_key", self.lang))
        from openai import OpenAI  # imported lazily so tests run without it

        self.settings = settings
        self.used_tokens = 0
        self.client = OpenAI(api_key=settings.api_key, base_url=settings.base_url, timeout=180, max_retries=3)

    def chat(self, messages: list[dict], tools: list[dict] | None = None) -> dict:
        kwargs: dict[str, Any] = dict(model=self.settings.model, messages=messages, temperature=self.settings.temperature)
        if tools:
            kwargs["tools"] = tools
            kwargs["tool_choice"] = "auto"
        try:
            resp = self.client.chat.completions.create(**kwargs)
        except Exception as e:  # noqa: BLE001 - turn network/auth errors into friendly messages
            raise LLMError(explain_error(e, self.lang)) from e
        usage = getattr(resp, "usage", None)
        self.used_tokens += int(getattr(usage, "total_tokens", 0) or 0)
        m = resp.choices[0].message
        calls = [
            {"id": tc.id, "type": "function", "function": {"name": tc.function.name, "arguments": tc.function.arguments or "{}"}}
            for tc in (m.tool_calls or [])
        ]
        out: dict[str, Any] = {"role": "assistant", "content": m.content or ""}
        if calls:
            out["tool_calls"] = calls
        return out


def explain_error(e: Exception, lang: str = "zh") -> str:
    s = f"{type(e).__name__}: {e}"
    low = s.lower()
    if "401" in s or "authentication" in low or "invalid api key" in low:
        return t("err_auth", lang)
    if "402" in s or "insufficient" in low or "balance" in low:
        return t("err_balance", lang)
    if "429" in s or "rate" in low:
        return t("err_rate", lang)
    if "timeout" in low or "timed out" in low:
        return t("err_timeout", lang)
    if "connection" in low:
        return t("err_conn", lang)
    return t("err_other", lang) + s[:300]


class ScriptedLLM:
    """For tests: returns pre-written replies in order, or builds them from a function."""

    def __init__(self, script: list[dict] | Callable[[list[dict]], dict]):
        self.script = script
        self.calls: list[list[dict]] = []
        self.used_tokens = 0

    def chat(self, messages: list[dict], tools: list[dict] | None = None) -> dict:
        self.calls.append(messages)
        if callable(self.script):
            return self.script(messages)
        if not self.script:
            return {"role": "assistant", "content": "(end of script)"}
        return self.script.pop(0)


def tool_call(name: str, args: dict, idx: int = 0) -> dict:
    """Test helper: build one tool call."""
    return {"id": f"call_{name}_{idx}", "type": "function", "function": {"name": name, "arguments": json.dumps(args, ensure_ascii=False)}}
