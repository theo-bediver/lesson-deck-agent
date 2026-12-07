"""Agent 主循环：模型 ⇄ 工具，直到模型给出最终答复。思路和 Claude Code 一样。"""
from __future__ import annotations

import json
from typing import Callable

from .llm import LLMError
from .memory import REFLECT_PROMPT, Memory, parse_reflection
from .prompts import build_system
from .session import Session
from .tools import Ctx, dispatch, preview, schemas

MAX_STEPS = 40
KEEP_RECENT = 14  # 最近这么多条消息保持完整，更早的长工具结果会被截短

LABELS = {
    "list_files": lambda a: "查看上传的文件",
    "read_document": lambda a: f"阅读 {a.get('path', '')}",
    "inspect_template": lambda a: f"分析模板 {a.get('path', '')}",
    "set_outline": lambda a: f"制定大纲（{len(a.get('slides', []))} 页）",
    "write_slides": lambda a: "撰写第 " + "、".join(str(s.get("index")) for s in a.get("slides", [])[:8]) + " 页",
    "delete_slides": lambda a: f"删除第 {a.get('pages')} 页",
    "view_deck": lambda a: "查看草稿",
    "render_deck": lambda a: "生成 PPT 和讲课流程卡",
    "remember": lambda a: f"记住：{a.get('text', '')}",
    "forget": lambda a: "删除一条记忆",
}


class Agent:
    def __init__(self, llm, session: Session, memory: Memory, ctx: Ctx, emit: Callable[[dict], None] | None = None,
                 reflect: bool = True):
        self.llm, self.session, self.memory, self.ctx = llm, session, memory, ctx
        self.emit = emit or (lambda e: None)
        self.ctx.emit = self.emit
        self.reflect_enabled = reflect

    # ---- 上下文 ----
    def _system(self) -> dict:
        files = [p.name for p in sorted(self.ctx.uploads.glob("*")) if p.is_file()]
        deck = self.session.deck
        if deck.get("slides"):
            done = sum(1 for s in deck["slides"] if not s.get("_draft"))
            summary = f"《{deck['meta'].get('title', '')}》共 {len(deck['slides'])} 页，已写 {done} 页。需要细节就调用 view_deck。"
        else:
            summary = "（还没有草稿）"
        return {"role": "system", "content": build_system(self.memory.as_prompt(), "、".join(files) or "（无）", summary)}

    def _context(self) -> list[dict]:
        msgs = []
        n = len(self.session.messages)
        for i, m in enumerate(self.session.messages):
            m = {k: v for k, v in m.items() if k != "display"}
            if i < n - KEEP_RECENT and m["role"] == "tool" and len(m["content"]) > 1200:
                m["content"] = m["content"][:1200] + "…（较早的结果已截短）"
            msgs.append(m)
        return [self._system()] + msgs

    # ---- 主循环 ----
    def run(self, text: str, attachments: list[str] | None = None) -> str:
        content = text
        if attachments:
            content += "\n\n[老师刚上传了文件：" + "、".join(f"uploads/{a}" for a in attachments) + "]"
        self.session.messages.append({"role": "user", "content": content, "display": text})
        self.session.save()
        turn_start = len(self.session.messages) - 1
        final = ""
        for _ in range(MAX_STEPS):
            self.emit({"type": "status", "text": "思考中…"})
            try:
                msg = self.llm.chat(self._context(), tools=schemas())
            except LLMError as e:
                self.emit({"type": "error", "text": str(e)})
                self.session.save()
                return ""
            self.session.messages.append(msg)
            calls = msg.get("tool_calls") or []
            if msg.get("content") and calls:
                self.emit({"type": "assistant", "text": msg["content"], "partial": True})
            if not calls:
                final = msg.get("content", "")
                self.emit({"type": "assistant", "text": final})
                break
            for tc in calls:
                name = tc["function"]["name"]
                try:
                    args = json.loads(tc["function"]["arguments"] or "{}")
                    if not isinstance(args, dict):
                        raise ValueError
                except (json.JSONDecodeError, ValueError):
                    args, result = {}, {"error": "参数不是合法的 JSON，请重新调用。"}
                else:
                    self.emit({"type": "tool", "name": name, "label": LABELS.get(name, lambda a: name)(args)})
                    result = dispatch(name, args, self.ctx)
                self.emit({"type": "tool_result", "name": name, "ok": "error" not in result, "preview": preview(result)})
                self.session.messages.append({"role": "tool", "tool_call_id": tc["id"],
                                              "content": json.dumps(result, ensure_ascii=False)})
            self.session.save()
        else:
            final = "这次的步骤太多，我先停在这里。你可以说“继续”，我接着做。"
            self.session.messages.append({"role": "assistant", "content": final})
            self.emit({"type": "assistant", "text": final})
        self.session.save()
        if self.reflect_enabled:
            self._reflect(turn_start, final)
        return final

    # ---- 回合结束后整理记忆（和 Claude 的后台记忆整理同一思路）----
    def _reflect(self, start: int, final: str) -> None:
        user_texts = [m.get("display", m["content"]) for m in self.session.messages[start:] if m["role"] == "user"]
        if not any(len(t) > 4 for t in user_texts):
            return
        dialog = "\n".join("老师：" + t for t in user_texts) + "\n助手：" + final[:800]
        prompt = REFLECT_PROMPT.replace("{memory}", self.memory.as_prompt()).replace("{dialog}", dialog)
        try:
            out = self.llm.chat([{"role": "user", "content": prompt}])
        except LLMError:
            return
        before = {i["id"]: i["text"] for i in self.memory.items}
        for it in parse_reflection(out.get("content", "")):
            item = self.memory.add(it["text"], it["category"], source="auto")
            if before.get(item["id"]) != item["text"]:  # 只提示新增或更新的
                self.emit({"type": "memory", "item": item})
