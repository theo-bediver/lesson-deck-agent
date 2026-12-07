"""Agent loop: model ⇄ tools until the model gives a final answer. Same idea as Claude Code."""
from __future__ import annotations

import json
from typing import Callable

from .i18n import STR, lang_name, t
from .llm import LLMError
from .memory import REFLECT_PROMPT, Memory, parse_reflection
from .prompts import build_system
from .session import Session
from .tools import Ctx, dispatch, preview, schemas_for

MAX_STEPS = 40
KEEP_RECENT = 14  # the most recent messages stay intact; older long tool results are trimmed


def label(name: str, a: dict, lang: str) -> str:
    if name == "read_document" or name == "inspect_template":
        return t("t_" + name, lang, path=a.get("path", ""))
    if name == "set_outline":
        return t("t_set_outline", lang, n=len(a.get("slides", [])))
    if name == "write_slides":
        return t("t_write_slides", lang, pages=", ".join(str(s.get("index")) for s in a.get("slides", [])[:8]))
    if name == "delete_slides":
        return t("t_delete_slides", lang, pages=a.get("pages"))
    if name == "remember":
        return t("t_remember", lang, text=a.get("text", ""))
    key = "t_" + name
    return t(key, lang) if key in STR else name


class Agent:
    def __init__(self, llm, session: Session, memory: Memory, ctx: Ctx, emit: Callable[[dict], None] | None = None,
                 reflect: bool = True, extra_system: str = "", budget_tokens: int = 0):
        self.llm, self.session, self.memory, self.ctx = llm, session, memory, ctx
        self.emit = emit or (lambda e: None)
        self.ctx.emit = self.emit
        self.reflect_enabled = reflect
        self.extra_system = extra_system
        self.budget_tokens = budget_tokens  # 0 = no limit
        self.stopped_for_budget = False

    @property
    def lang(self) -> str:
        return self.ctx.ui_lang

    # ---- context ----
    def _system(self) -> dict:
        files = [p.name for p in sorted(self.ctx.uploads.glob("*")) if p.is_file()]
        deck = self.session.deck
        if deck.get("slides"):
            done = sum(1 for s in deck["slides"] if not s.get("_draft"))
            summary = f"'{deck['meta'].get('title', '')}', {len(deck['slides'])} slides, {done} written. Call view_deck for details."
        else:
            summary = "(no draft yet)"
        content = build_system(self.memory.as_prompt(), ", ".join(files) or "(none)", summary, lang_name(self.lang))
        if self.ctx.engine:
            content += ("\n\n# Design engine\nThe teacher chose the design engine '" + self.ctx.engine + "'. Plan and confirm the outline "
                        "as usual (set_outline). After confirmation, build the deck with the engine: call use_skill('" + self.ctx.engine +
                        "') and follow its workflow, using the confirmed outline, teaching notes and the teacher's materials as the "
                        "content source; deliver the exported .pptx with deliver_file. Fall back to write_slides/render_deck only if the "
                        "skill fails, and say so.")
        if self.extra_system:
            content += "\n\n" + self.extra_system
        return {"role": "system", "content": content}

    def _context(self) -> list[dict]:
        msgs = []
        n = len(self.session.messages)
        for i, m in enumerate(self.session.messages):
            m = {k: v for k, v in m.items() if k != "display"}
            if i < n - KEEP_RECENT and m["role"] == "tool" and len(m["content"]) > 1200:
                m["content"] = m["content"][:1200] + "… (older result trimmed)"
            msgs.append(m)
        return [self._system()] + msgs

    # ---- main loop ----
    def run(self, text: str, attachments: list[str] | None = None) -> str:
        content = text
        if attachments:
            content += "\n\n[The teacher just uploaded: " + ", ".join(f"uploads/{a}" for a in attachments) + "]"
        self.session.messages.append({"role": "user", "content": content, "display": text})
        self.session.save()
        turn_start = len(self.session.messages) - 1
        final = ""
        for _ in range(MAX_STEPS):
            self.emit({"type": "status"})
            try:
                msg = self.llm.chat(self._context(), tools=schemas_for(self.ctx))
            except LLMError as e:
                self.emit({"type": "error", "text": str(e)})
                self.session.save()
                return ""
            self.session.messages.append(msg)
            if self.budget_tokens and getattr(self.llm, "used_tokens", 0) > self.budget_tokens:
                self.stopped_for_budget = True
                if msg.get("tool_calls"):  # unanswered tool calls would break the next request
                    self.session.messages.pop()
                final = "Stopped: token budget for this run was reached."
                self.emit({"type": "error", "text": final})
                break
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
                    args, result = {}, {"error": "Arguments were not valid JSON. Call the tool again."}
                else:
                    self.emit({"type": "tool", "name": name, "label": label(name, args, self.lang)})
                    result = dispatch(name, args, self.ctx)
                self.emit({"type": "tool_result", "name": name, "ok": "error" not in result, "preview": preview(result)})
                self.session.messages.append({"role": "tool", "tool_call_id": tc["id"],
                                              "content": json.dumps(result, ensure_ascii=False)})
            self.session.save()
        else:
            final = t("too_many_steps", self.lang)
            self.session.messages.append({"role": "assistant", "content": final})
            self.emit({"type": "assistant", "text": final})
        self.session.save()
        if self.reflect_enabled:
            self._reflect(turn_start, final)
        return final

    # ---- after each turn, update memory (same idea as Claude's background memory pass) ----
    def _reflect(self, start: int, final: str) -> None:
        user_texts = [m.get("display", m["content"]) for m in self.session.messages[start:] if m["role"] == "user"]
        if not any(len(x) > 4 for x in user_texts):
            return
        dialog = "\n".join("Teacher: " + x for x in user_texts) + "\nAssistant: " + final[:800]
        prompt = REFLECT_PROMPT.replace("{memory}", self.memory.as_prompt()).replace("{dialog}", dialog)
        try:
            out = self.llm.chat([{"role": "user", "content": prompt}])
        except LLMError:
            return
        before = {i["id"]: i["text"] for i in self.memory.items}
        for it in parse_reflection(out.get("content", "")):
            item = self.memory.add(it["text"], it["category"], source="auto")
            if before.get(item["id"]) != item["text"]:  # only announce new or changed items
                self.emit({"type": "memory", "item": item})
