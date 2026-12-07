"""模型调用层：OpenAI 兼容的 chat.completions + 工具调用。"""
from __future__ import annotations

import json
from typing import Any, Callable

from .config import Settings


class LLMError(RuntimeError):
    pass


class LLM:
    def __init__(self, settings: Settings):
        if not settings.api_key:
            raise LLMError("还没有设置 API Key。请先在“设置”里填写。")
        from openai import OpenAI  # 延迟导入，测试时可不装

        self.settings = settings
        self.client = OpenAI(api_key=settings.api_key, base_url=settings.base_url, timeout=180, max_retries=3)

    def chat(self, messages: list[dict], tools: list[dict] | None = None) -> dict:
        kwargs: dict[str, Any] = dict(model=self.settings.model, messages=messages, temperature=self.settings.temperature)
        if tools:
            kwargs["tools"] = tools
            kwargs["tool_choice"] = "auto"
        try:
            resp = self.client.chat.completions.create(**kwargs)
        except Exception as e:  # noqa: BLE001 - 把各种网络/鉴权错误统一成中文提示
            raise LLMError(explain_error(e)) from e
        m = resp.choices[0].message
        calls = [
            {"id": tc.id, "type": "function", "function": {"name": tc.function.name, "arguments": tc.function.arguments or "{}"}}
            for tc in (m.tool_calls or [])
        ]
        out: dict[str, Any] = {"role": "assistant", "content": m.content or ""}
        if calls:
            out["tool_calls"] = calls
        return out


def explain_error(e: Exception) -> str:
    s = f"{type(e).__name__}: {e}"
    low = s.lower()
    if "401" in s or "authentication" in low or "invalid api key" in low:
        return "API Key 不正确或已失效，请在“设置”里检查。"
    if "402" in s or "insufficient" in low or "balance" in low:
        return "API 账户余额不足，请到服务商网站充值。"
    if "429" in s or "rate" in low:
        return "请求太频繁或服务繁忙，请稍等一会儿再试。"
    if "timeout" in low or "timed out" in low:
        return "连接超时，请检查网络后重试。"
    if "connection" in low:
        return "连不上模型服务，请检查网络，或确认设置里的接口地址正确。"
    return "调用模型出错：" + s[:300]


class ScriptedLLM:
    """测试用：按顺序返回预先写好的回复，或由函数根据对话生成回复。"""

    def __init__(self, script: list[dict] | Callable[[list[dict]], dict]):
        self.script = script
        self.calls: list[list[dict]] = []

    def chat(self, messages: list[dict], tools: list[dict] | None = None) -> dict:
        self.calls.append(messages)
        if callable(self.script):
            return self.script(messages)
        if not self.script:
            return {"role": "assistant", "content": "（脚本结束）"}
        return self.script.pop(0)


def tool_call(name: str, args: dict, idx: int = 0) -> dict:
    """测试辅助：构造一个工具调用。"""
    return {"id": f"call_{name}_{idx}", "type": "function", "function": {"name": name, "arguments": json.dumps(args, ensure_ascii=False)}}
