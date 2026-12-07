"""End-to-end tests with a fake model: full flow, generated PPT, flow card and memory. Run: python -m pytest -q"""
from __future__ import annotations

from pathlib import Path

from pptx import Presentation

from app.agent import Agent
from app.llm import ScriptedLLM, tool_call
from app.memory import Memory
from app.session import Session
from app.tools import Ctx

from .fake_llm import FakeTeacherLLM


def make(tmp: Path, llm, ui_lang: str = "zh"):
    ws = tmp / "ws"
    (ws / "uploads").mkdir(parents=True)
    (ws / "output").mkdir()
    sess, mem = Session(tmp / "sessions"), Memory(tmp / "memory.json")
    events: list[dict] = []
    agent = Agent(llm, sess, mem, Ctx(workspace=ws, session=sess, memory=mem, ui_lang=ui_lang), emit=events.append)
    return agent, ws, sess, mem, events


def test_full_flow(tmp_path):
    agent, ws, sess, mem, events = make(tmp_path, FakeTeacherLLM())
    reply = agent.run("七年级生物《病毒》，20 分钟，课件简洁一点")
    assert "大纲" in reply and len(sess.deck["slides"]) == 7
    reply = agent.run("可以，开始做吧")
    assert "做好了" in reply
    pptx = ws / sess.outputs[0]
    assert pptx.exists() and (ws / sess.outputs[1]).exists()
    prs = Presentation(str(pptx))
    assert len(prs.slides) == 7
    assert "过渡语" in prs.slides[2].notes_slide.notes_text_frame.text
    assert any("简洁" in m["text"] for m in mem.items)
    assert any(e["type"] == "files" for e in events)


def test_validation_errors_are_returned_to_model(tmp_path):
    long = "很长" * 40
    llm = ScriptedLLM([
        {"role": "assistant", "content": "", "tool_calls": [tool_call("set_outline", {"title": "t", "slides": [{"type": "bullets", "title": "a"}]})]},
        {"role": "assistant", "content": "", "tool_calls": [tool_call("write_slides", {"slides": [{"index": 1, "type": "bullets", "title": "a", "bullets": [long]}]}, 1)]},
        {"role": "assistant", "content": "好的"},
    ])
    agent, ws, sess, mem, events = make(tmp_path, llm)
    agent.reflect_enabled = False
    agent.run("测试")
    tool_msgs = [m for m in sess.messages if m["role"] == "tool"]
    assert "too long" in tool_msgs[-1]["content"]
    assert sess.deck["slides"][0].get("_draft")


def test_bad_json_arguments(tmp_path):
    bad = {"role": "assistant", "content": "", "tool_calls": [{"id": "x", "type": "function", "function": {"name": "list_files", "arguments": "{oops"}}]}
    agent, *_ , events = make(tmp_path, ScriptedLLM([bad, {"role": "assistant", "content": "完成"}]))
    agent.reflect_enabled = False
    assert agent.run("hi") == "完成"


def test_path_escape_blocked(tmp_path):
    agent, ws, sess, mem, events = make(tmp_path, ScriptedLLM([]))
    from app.tools import dispatch
    res = dispatch("read_document", {"path": "../../etc/passwd"}, agent.ctx)
    assert "error" in res


def test_english_lesson_labels(tmp_path):
    """An English lesson gets English notes and an English flow card name."""
    from .sample_deck import OUTLINE, SLIDES
    import copy
    outline = dict(copy.deepcopy(OUTLINE), language="en")
    llm = ScriptedLLM([
        {"role": "assistant", "content": "", "tool_calls": [tool_call("set_outline", outline)]},
        {"role": "assistant", "content": "", "tool_calls": [tool_call("write_slides", {"slides": copy.deepcopy(SLIDES)}, 1)]},
        {"role": "assistant", "content": "", "tool_calls": [tool_call("render_deck", {}, 2)]},
        {"role": "assistant", "content": "Done"},
    ])
    agent, ws, sess, mem, events = make(tmp_path, llm, ui_lang="en")
    agent.reflect_enabled = False
    agent.run("Year 7 biology, viruses")
    assert sess.outputs[1].endswith("Lesson flow card.docx")
    prs = Presentation(str(ws / sess.outputs[0]))
    assert "Transition:" in prs.slides[2].notes_slide.notes_text_frame.text
