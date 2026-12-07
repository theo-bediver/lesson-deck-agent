"""Fake model: no network, follows a fixed script of tool calls. Used by tests and the offline UI demo (LESSON_AGENT_FAKE=1)."""
from __future__ import annotations

import copy
import json

from app.llm import tool_call

from .sample_deck import OUTLINE, SLIDES


class FakeTeacherLLM:
    def chat(self, messages, tools=None):
        last = messages[-1]
        if last["role"] == "user" and last["content"].startswith("You maintain a teacher"):
            return {"role": "assistant", "content": json.dumps(
                {"items": [{"text": "教七年级生物，喜欢简洁的课件", "category": "profile"}]}, ensure_ascii=False)}
        if not tools:
            return {"role": "assistant", "content": "OK"}
        # what the teacher said this turn, and the tools already called this turn
        i = max(k for k, m in enumerate(messages) if m["role"] == "user")
        said = messages[i]["content"]
        used = [json.loads(m["content"]) and m for m in messages[i + 1:] if m["role"] == "tool"]
        names = [c["function"]["name"] for m in messages[i + 1:] if m["role"] == "assistant" for c in m.get("tool_calls", [])]
        if any(w in said for w in ("开始", "可以", "确认", "做吧", "start", "go ahead")):
            if "write_slides" not in names:
                return self._call("write_slides", {"slides": copy.deepcopy(SLIDES[:4])})
            if names.count("write_slides") == 1:
                return self._call("write_slides", {"slides": copy.deepcopy(SLIDES[4:])})
            if "render_deck" not in names:
                return self._call("render_deck", {})
            res = json.loads(used[-1]["content"])
            return {"role": "assistant", "content": f"做好了！共 {len(SLIDES)} 页，约 20 分钟。\n- PPT：{res['files'][0]}\n- 讲课流程卡：{res['files'][1]}\n请打开检查，尤其是知识点。需要调整哪里告诉我。"}
        if "set_outline" not in names:
            return self._call("set_outline", copy.deepcopy(OUTLINE))
        lines = "\n".join(f"{k + 1}. {s['title']}" for k, s in enumerate(OUTLINE["slides"]))
        return {"role": "assistant", "content": f"我先拟了大纲（主线：{OUTLINE['storyline']}）：\n{lines}\n可以开始做了吗？"}

    @staticmethod
    def _call(name, args):
        return {"role": "assistant", "content": "", "tool_calls": [tool_call(name, args)]}
