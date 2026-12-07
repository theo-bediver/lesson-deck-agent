"""Unattended runs: outline phase, teacher confirmation, generate phase, weekly plan, missing info, lock."""
from __future__ import annotations

import copy
import json

import pytest

from app.config import Settings
from app.llm import tool_call
from app.runner import RunLock, run_task
from app.workspace import CONFIRMED, DONE, NEEDS_INFO, OUTLINE_READY, TaskStore

from .sample_deck import OUTLINE, SLIDES


class PhaseLLM:
    """Acts according to the phase named in the system prompt."""

    def __init__(self, ask_info: bool = False):
        self.ask_info = ask_info
        self.used_tokens = 0

    def chat(self, messages, tools=None):
        self.used_tokens += 1000
        system = messages[0]["content"]
        i = max(k for k, m in enumerate(messages) if m["role"] == "user")
        done = [c["function"]["name"] for m in messages[i + 1:] if m["role"] == "assistant" for c in m.get("tool_calls", [])]

        def call(name, args):
            return {"role": "assistant", "content": "", "tool_calls": [tool_call(name, args, len(done))]}

        if "OUTLINE PHASE" in system:
            if self.ask_info:
                return call("request_info", {"questions": ["哪个年级？"]}) if not done else {"role": "assistant", "content": "缺年级"}
            return call("set_outline", copy.deepcopy(OUTLINE)) if not done else {"role": "assistant", "content": "大纲已拟好"}
        if "GENERATE PHASE" in system:
            if done.count("write_slides") == 0:
                return call("write_slides", {"slides": copy.deepcopy(SLIDES[:4])})
            if done.count("write_slides") == 1:
                return call("write_slides", {"slides": copy.deepcopy(SLIDES[4:])})
            if "render_deck" not in done:
                return call("render_deck", {})
            return {"role": "assistant", "content": "已生成"}
        if "WEEKLY PLANNING" in system:
            if not done:
                return call("create_inbox_item", {"name": "2026-12-15 病毒", "task": "七年级生物，病毒，20 分钟"})
            return {"role": "assistant", "content": "建好了 1 节"}
        return {"role": "assistant", "content": "?"}


@pytest.fixture()
def env(tmp_path, monkeypatch):
    monkeypatch.setenv("LESSON_AGENT_HOME", str(tmp_path / "home"))
    s = Settings()
    s.workspace = str(tmp_path / "lessons")
    s.language = "zh"
    s.save()
    lay = s.layout()
    item = lay.inbox / "2026-12-15 病毒"
    item.mkdir()
    (item / "课程要求.txt").write_text("七年级生物《病毒》，20 分钟", encoding="utf-8")
    return s, lay


def test_outline_then_confirm_then_generate(env):
    s, lay = env
    llm = PhaseLLM()
    rec = run_task("nightly", s, llm_factory=lambda: llm)
    assert rec["result"] == "ok" and rec["outlined"] == ["2026-12-15 病毒"]
    store = TaskStore(lay)
    assert store.get("2026-12-15 病毒")["status"] == OUTLINE_READY
    assert (lay.review / "2026-12-15 病毒" / "大纲.md").exists()
    # nothing is generated before the teacher confirms
    rec = run_task("nightly", s, llm_factory=lambda: llm)
    assert rec["generated"] == []
    store.set("2026-12-15 病毒", status=CONFIRMED)
    rec = run_task("nightly", s, llm_factory=lambda: llm)
    assert rec["generated"] == ["2026-12-15 病毒"]
    store = TaskStore(lay)
    it = store.get("2026-12-15 病毒")
    assert it["status"] == DONE
    assert any(o.endswith(".pptx") for o in it["outputs"]) and any("备课报告" in o for o in it["outputs"])
    assert not (lay.inbox / "2026-12-15 病毒").exists()          # materials moved to Done
    assert not (lay.review / "2026-12-15 病毒").exists()         # review folder cleaned
    assert list((lay.done).rglob("课程要求.txt"))


def test_missing_info_goes_to_review(env):
    s, lay = env
    rec = run_task("nightly", s, llm_factory=lambda: PhaseLLM(ask_info=True))
    assert rec["needs_info"] == ["2026-12-15 病毒"]
    assert TaskStore(lay).get("2026-12-15 病毒")["status"] == NEEDS_INFO
    assert "哪个年级" in (lay.review / "2026-12-15 病毒" / "问题.md").read_text(encoding="utf-8")


def test_weekly_plan_creates_items(env):
    s, lay = env
    (lay.plan / "教学进度.txt").write_text("12月15日 病毒", encoding="utf-8")
    import shutil
    shutil.rmtree(lay.inbox / "2026-12-15 病毒")
    rec = run_task("weekly", s, llm_factory=lambda: PhaseLLM())
    assert rec["created"] == ["2026-12-15 病毒"]
    assert rec["outlined"] == ["2026-12-15 病毒"]


def test_budget_stops_run(env):
    s, lay = env
    s.run_budget_tokens = 500
    rec = run_task("nightly", s, llm_factory=lambda: PhaseLLM())
    assert rec["budget_hit"] is True


def test_lock_prevents_parallel_runs(env):
    s, lay = env
    with RunLock(lay.agent / "run.lock") as first:
        assert first.ok
        rec = run_task("nightly", s, llm_factory=lambda: PhaseLLM())
        assert rec["result"].startswith("skipped")


def test_schedule_xml():
    from app.schedule import build_xml
    x = build_xml({"id": "weekly", "time": "20:00", "days": "SUN"})
    assert "<Sunday />" in x and "--run-task weekly" in x and "<StartWhenAvailable>true" in x
