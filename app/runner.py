"""Unattended runs, started by Windows Task Scheduler (`LessonDeckAgent.exe --run-task <id>`) or "Run now".

Inbox task ("inbox"):
  - new items          → outline phase: read materials, set_outline, write the outline for the teacher, stop
  - confirmed items    → generate phase: write slides, render, report, move to Done
Weekly plan task ("plan"):
  - read the Plan folder, create inbox items for next week, then run the outline phase for them

The teacher confirms outlines in the app; nothing is generated without that confirmation.
"""
from __future__ import annotations

import datetime as dt
import json
import logging
import os
import time
import traceback
from pathlib import Path
from typing import Callable

from .agent import Agent
from .config import Settings, data_dir
from .i18n import norm
from .memory import Memory
from .session import Session
from .tools import Ctx
from .workspace import (CONFIRMED, DONE, FAILED, GENERATING, NEEDS_INFO, NEW, OUTLINE_READY, Layout, TaskStore,
                        item_files, move_item_to_done, outline_markdown, read_task_md, report_markdown, unique)

log = logging.getLogger("lesson_agent")
LOCK_STALE_SECONDS = 3 * 3600

OUTLINE_PHASE = """# UNATTENDED RUN — OUTLINE PHASE
The teacher is not present. Prepare only the outline for the lesson below.
1. Read every material file listed below (read_document) and the task notes.
2. Call set_outline once (all slides, types, titles, goals, storyline, total_minutes, language).
   Template: {template}
3. Do NOT write slide content and do NOT render. The teacher will confirm the outline in the app first.
4. If essential information (subject, grade, topic, duration) is missing and not in memory, call request_info with 1-3 questions instead of guessing.
Finish with one short sentence for the teacher.

Lesson: {name}
Material files: {files}
Task notes:
{task}"""

GENERATE_PHASE = """# UNATTENDED RUN — GENERATE PHASE
The teacher has confirmed the outline{notes}. The teacher is not present: do not ask questions.
Write every slide with write_slides (3-6 per call, all fields), then call render_deck, fix any issues and render again if needed.
Finish with a two-sentence summary for the teacher."""

PLAN_PHASE = """# UNATTENDED RUN — WEEKLY PLANNING
The teacher is not present. Read the teaching plan documents listed below and find the lessons scheduled between {start} and {end}.
Call list_inbox first to avoid duplicates. For each lesson, call create_inbox_item with a folder name starting with its date
(YYYY-MM-DD) and a task description: subject, grade, topic, textbook pages, duration, language, any special requests.
Do not create items for lessons outside the period. Finish with a short list of what you created.

Plan documents: {files}"""


class RunLock:
    def __init__(self, path: Path):
        self.path = path
        self.ok = False

    def __enter__(self):
        if self.path.exists() and time.time() - self.path.stat().st_mtime < LOCK_STALE_SECONDS:
            return self
        self.path.write_text(str(os.getpid()), encoding="utf-8")
        self.ok = True
        return self

    def __exit__(self, *a):
        if self.ok:
            self.path.unlink(missing_ok=True)


class Runner:
    def __init__(self, settings: Settings, llm_factory: Callable[[], object] | None = None,
                 emit: Callable[[dict], None] | None = None):
        self.s = settings
        self.lang = settings.ui_lang()
        self.layout = settings.layout()
        self.store = TaskStore(self.layout)
        self.memory = Memory(data_dir() / "memory.json")
        self.sessions_dir = data_dir() / "sessions"
        self.emit = emit or (lambda e: None)
        if llm_factory is None:
            from .llm import LLM
            llm_factory = lambda: LLM(settings)  # noqa: E731
        self.llm = llm_factory()
        self.summary = {"outlined": [], "needs_info": [], "generated": [], "failed": [], "created": [], "budget_hit": False}

    # ---- helpers ----
    def _budget_left(self) -> int:
        return max(0, self.s.run_budget_tokens - getattr(self.llm, "used_tokens", 0))

    def _ctx(self, sess: Session, mode: str, item: str = "") -> Ctx:
        engine = ""
        if mode == "generate" and self.s.engine and self.s.engine != "fast":
            from .skills import status
            engine = self.s.engine if status(self.s.engine)["ready"] else ""
        return Ctx(workspace=self.layout.root, session=sess, memory=self.memory, ui_lang=self.lang,
                   done_dir=self.layout.done, mode=mode, item=item, engine=engine)

    def _template_hint(self) -> str:
        t = self.layout.default_template()
        return self.layout.rel(t) if t else "(none: use the built-in theme unless the materials include a .pptx template)"

    # ---- phases ----
    def outline(self, name: str) -> None:
        sess = Session(self.sessions_dir)
        sess.title = name
        self.store.set(name, status=GENERATING, session_id=sess.id, message="")
        ctx = self._ctx(sess, "outline", name)
        questions: list[str] = []
        ctx.on_info_needed = questions.extend
        files = [self.layout.rel(p) for p in item_files(self.layout, name)]
        prompt = OUTLINE_PHASE.format(template=self._template_hint(), name=name, files=", ".join(files) or "(none)",
                                      task=read_task_md(self.layout, name) or "(none)")
        agent = Agent(self.llm, sess, self.memory, ctx, emit=self.emit, reflect=False, extra_system=prompt,
                      budget_tokens=self.s.run_budget_tokens)
        reply = agent.run(f"[Scheduled run] Prepare the outline for: {name}")
        if agent.stopped_for_budget:
            self.summary["budget_hit"] = True
        if questions:
            folder = self.layout.review / name
            folder.mkdir(parents=True, exist_ok=True)
            head = "需要老师补充的信息" if self.lang != "en" else "Information needed from the teacher"
            (folder / ("问题.md" if self.lang != "en" else "questions.md")).write_text(
                f"# {name} — {head}\n\n" + "\n".join(f"- {q}" for q in questions) + "\n", encoding="utf-8")
            self.store.set(name, status=NEEDS_INFO, message="\n".join(questions))
            self.summary["needs_info"].append(name)
        elif sess.deck.get("slides"):
            md = outline_markdown(sess.deck, sess.deck["meta"].get("language") or self.lang)
            folder = self.layout.review / name
            folder.mkdir(parents=True, exist_ok=True)
            (folder / ("大纲.md" if self.lang != "en" else "outline.md")).write_text(md, encoding="utf-8")
            self.store.set(name, status=OUTLINE_READY, message=reply[:300])
            self.summary["outlined"].append(name)
        else:
            self.store.set(name, status=FAILED, message=reply[:300] or "No outline produced.")
            self.summary["failed"].append(name)

    def generate(self, name: str, notes: str = "") -> None:
        it = self.store.get(name)
        sess = Session(self.sessions_dir, it.get("session_id") or None)
        self.store.set(name, status=GENERATING)
        ctx = self._ctx(sess, "generate", name)
        rendered: dict = {}
        ctx.on_rendered = lambda files, issues: rendered.update(files=files, issues=issues)
        agent = Agent(self.llm, sess, self.memory, ctx, emit=self.emit, reflect=False,
                      extra_system=GENERATE_PHASE.format(notes=f" with these notes: {notes}" if notes else ""),
                      budget_tokens=self.s.run_budget_tokens)
        agent.run("[Scheduled run] The outline is confirmed. Please build the deck now.")
        if agent.stopped_for_budget:
            self.summary["budget_hit"] = True
        if rendered.get("files"):
            finish_item(self.layout, self.store, name, sess, rendered["files"], rendered.get("issues", []),
                        getattr(self.llm, "used_tokens", 0), self.lang)
            self.summary["generated"].append(name)
        else:
            self.store.set(name, status=FAILED, message="The deck was not rendered.")
            self.summary["failed"].append(name)

    def plan(self) -> None:
        files = [self.layout.rel(p) for p in sorted(self.layout.plan.rglob("*")) if p.is_file() and not p.name.startswith("~$")]
        if not files:
            return
        today = dt.date.today()
        start = today + dt.timedelta(days=(7 - today.weekday()) % 7 or 7)  # next Monday
        end = start + dt.timedelta(days=6)
        sess = Session(self.sessions_dir)
        sess.title = f"Plan {start}"
        ctx = self._ctx(sess, "plan")
        ctx.on_new_item = self._create_item
        agent = Agent(self.llm, sess, self.memory, ctx, emit=self.emit, reflect=False,
                      extra_system=PLAN_PHASE.format(start=start, end=end, files=", ".join(files)),
                      budget_tokens=self.s.run_budget_tokens)
        agent.run("[Scheduled run] Create next week's lessons from the plan.")

    def _create_item(self, name: str, task: str) -> str:
        safe = "".join(c for c in name if c not in '<>:"/\\|?*').strip()[:60] or "lesson"
        folder = self.layout.inbox / safe
        if folder.exists():
            return f"{safe} (already exists)"
        folder.mkdir(parents=True)
        (folder / ("任务.md" if self.lang != "en" else "task.md")).write_text(task.strip() + "\n", encoding="utf-8")
        self.summary["created"].append(safe)
        return safe

    # ---- task entry ----
    def run(self, kind: str) -> dict:
        if kind == "plan":
            self.plan()
        names = self.store.scan_inbox()
        for name in names:
            if self._budget_left() <= 0:
                self.summary["budget_hit"] = True
                break
            st = self.store.get(name)["status"]
            try:
                if st in (NEW, FAILED) and not self.store.get(name).get("tried_outline"):
                    self.store.set(name, tried_outline=True)
                    self.outline(name)
                elif st == CONFIRMED:
                    self.generate(name, self.store.get(name).get("notes", ""))
            except Exception as e:  # noqa: BLE001 - one bad lesson must not stop the others
                log.exception("item %s failed", name)
                self.store.set(name, status=FAILED, message=f"{type(e).__name__}: {e}")
                self.summary["failed"].append(name)
        self.summary["tokens"] = getattr(self.llm, "used_tokens", 0)
        return self.summary


def finish_item(layout: Layout, store: TaskStore, name: str, sess: Session, files: list[str], issues: list[str],
                usage: int, lang: str) -> None:
    """After a deck is rendered for an inbox item: write the report, move materials, mark done."""
    deck_folder = layout.root / Path(files[0]).parent
    lesson_lang = norm(sess.deck.get("meta", {}).get("language") or lang)
    report = unique(deck_folder / ("备课报告.md" if lesson_lang != "en" else "report.md"))
    report.write_text(report_markdown(sess.deck, files, issues, usage, lesson_lang), encoding="utf-8")
    move_item_to_done(layout, name, deck_folder, lesson_lang)
    review = layout.review / name
    if review.exists():
        import shutil
        shutil.rmtree(review, ignore_errors=True)
    store.set(name, status=DONE, outputs=files + [layout.rel(report)], message="")


def run_task(task_id: str, settings: Settings | None = None, llm_factory=None) -> dict:
    """Entry point for Windows Task Scheduler and the Run-now button."""
    s = settings or Settings.load()
    sched = next((x for x in s.schedules if x.get("id") == task_id), {"id": task_id, "kind": "inbox"})
    lay = s.layout()
    record = {"task": task_id, "kind": sched.get("kind"), "started": time.strftime("%Y-%m-%d %H:%M:%S")}
    with RunLock(lay.agent / "run.lock") as lock:
        if not lock.ok:
            record["result"] = "skipped: another run is active"
        else:
            try:
                r = Runner(s, llm_factory)
                record.update(r.run(sched.get("kind", "inbox")))
                record["result"] = "ok"
            except Exception as e:  # noqa: BLE001
                record["result"] = f"error: {type(e).__name__}: {e}"
                log.error(traceback.format_exc())
    record["finished"] = time.strftime("%Y-%m-%d %H:%M:%S")
    (lay.agent / "runs" / f"{time.strftime('%Y%m%d-%H%M%S')}-{task_id}.json").write_text(
        json.dumps(record, ensure_ascii=False, indent=1), encoding="utf-8")
    notify_summary(record, s.ui_lang())
    return record


def last_runs(settings: Settings, n: int = 10) -> list[dict]:
    folder = settings.layout().agent / "runs"
    out = []
    for p in sorted(folder.glob("*.json"), reverse=True)[:n]:
        try:
            out.append(json.loads(p.read_text(encoding="utf-8")))
        except (OSError, json.JSONDecodeError):
            continue
    return out


def notify_summary(record: dict, lang: str) -> None:
    o, q, g = len(record.get("outlined", [])), len(record.get("needs_info", [])), len(record.get("generated", []))
    if not (o or q or g) and str(record.get("result", "")).startswith("ok"):
        return
    if lang == "en":
        msg = f"{o} outline(s) to confirm, {q} lesson(s) need info, {g} deck(s) ready."
    else:
        msg = f"{o} 节课的大纲等你确认，{q} 节需要补充信息，{g} 份课件已完成。"
    if not str(record.get("result", "")).startswith("ok"):
        msg = str(record.get("result"))
    from .notify import toast
    toast("备课助手 · Lesson Deck Agent", msg)
