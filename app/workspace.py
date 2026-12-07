"""The fixed lesson folder: layout, inbox items and their task state.

    <root>/
      待备课 | Inbox       one sub-folder (or single file) per lesson to prepare
      模板 | Templates     default.pptx = the teacher's usual template
      教学计划 | Plan        optional weekly plan / timetable
      已完成 | Done        one folder per finished lesson
      待确认 | Review      lessons waiting for the teacher (outline to confirm, questions to answer)
      uploads             files attached in chat
      .agent/             task state, run logs, lock
Folder names are chosen in the UI language when the folder is first created, then kept.
"""
from __future__ import annotations

import json
import os
import shutil
import time
from dataclasses import dataclass
from pathlib import Path

NAMES = {
    "inbox": ("待备课", "Inbox"),
    "templates": ("模板", "Templates"),
    "plan": ("教学计划", "Plan"),
    "done": ("已完成", "Done"),
    "review": ("待确认", "Review"),
}

# Item statuses
NEW, OUTLINE_READY, NEEDS_INFO, CONFIRMED, GENERATING, DONE, FAILED = (
    "new", "outline_ready", "needs_info", "confirmed", "generating", "done", "failed")


@dataclass
class Layout:
    root: Path
    inbox: Path
    templates: Path
    plan: Path
    done: Path
    review: Path
    uploads: Path
    agent: Path

    @classmethod
    def ensure(cls, root: Path, lang: str = "zh") -> "Layout":
        root.mkdir(parents=True, exist_ok=True)
        agent = root / ".agent"
        agent.mkdir(exist_ok=True)
        names_file = agent / "folders.json"
        if names_file.exists():
            names = json.loads(names_file.read_text(encoding="utf-8"))
        else:
            k = 1 if lang == "en" else 0
            names = {key: pair[k] for key, pair in NAMES.items()}
            # keep folders that already exist in either language
            for key, pair in NAMES.items():
                for n in pair:
                    if (root / n).is_dir():
                        names[key] = n
            names_file.write_text(json.dumps(names, ensure_ascii=False), encoding="utf-8")
        paths = {key: root / names[key] for key in NAMES}
        for p in paths.values():
            p.mkdir(exist_ok=True)
        (root / "uploads").mkdir(exist_ok=True)
        (agent / "runs").mkdir(exist_ok=True)
        return cls(root=root, uploads=root / "uploads", agent=agent, **paths)

    def rel(self, p: Path) -> str:
        return str(p.relative_to(self.root)).replace("\\", "/")

    def default_template(self) -> Path | None:
        for name in ("default.pptx", "默认模板.pptx"):
            if (self.templates / name).exists():
                return self.templates / name
        pptx = sorted(self.templates.glob("*.pptx"))
        return pptx[0] if len(pptx) == 1 else None


class TaskStore:
    """State of inbox items, kept in .agent/tasks.json."""

    def __init__(self, layout: Layout):
        self.layout = layout
        self.path = layout.agent / "tasks.json"
        self.items: dict[str, dict] = {}
        if self.path.exists():
            try:
                self.items = json.loads(self.path.read_text(encoding="utf-8"))
            except (OSError, json.JSONDecodeError):
                self.items = {}

    def save(self) -> None:
        tmp = self.path.with_suffix(".tmp")
        tmp.write_text(json.dumps(self.items, ensure_ascii=False, indent=1), encoding="utf-8")
        os.replace(tmp, self.path)

    def get(self, name: str) -> dict:
        return self.items.setdefault(name, {"status": NEW, "session_id": "", "message": "", "outputs": []})

    def set(self, name: str, **kw) -> dict:
        it = self.get(name)
        it.update(kw, updated=time.strftime("%Y-%m-%d %H:%M"))
        self.save()
        return it

    def by_session(self, sid: str) -> str | None:
        return next((n for n, it in self.items.items() if it.get("session_id") == sid), None)

    def scan_inbox(self) -> list[str]:
        """Register new inbox entries; return names of all entries currently in the inbox."""
        names = []
        for p in sorted(self.layout.inbox.iterdir()):
            if p.name.startswith((".", "~$")):
                continue
            names.append(p.name)
            self.get(p.name)
        self.save()
        return names

    def listing(self) -> list[dict]:
        rows = []
        for name, it in self.items.items():
            rows.append({"name": name, **it})
        order = {OUTLINE_READY: 0, NEEDS_INFO: 1, CONFIRMED: 2, GENERATING: 3, NEW: 4, FAILED: 5, DONE: 6}
        return sorted(rows, key=lambda r: (order.get(r["status"], 9), r.get("updated", "")), reverse=False)


def item_files(layout: Layout, name: str) -> list[Path]:
    p = layout.inbox / name
    if p.is_file():
        return [p]
    if p.is_dir():
        return sorted(x for x in p.rglob("*") if x.is_file() and not x.name.startswith(("~$", ".")))
    return []


def read_task_md(layout: Layout, name: str) -> str:
    p = layout.inbox / name
    for cand in ([p / "task.md", p / "任务.md", p / "task.txt", p / "任务.txt"] if p.is_dir() else []):
        if cand.exists():
            from .tools.files import read_text_file
            return read_text_file(cand)[:3000]
    return ""


def unique(path: Path) -> Path:
    if not path.exists():
        return path
    k = 2
    while True:
        cand = path.with_name(f"{path.stem}-{k}{path.suffix}")
        if not cand.exists():
            return cand
        k += 1


def outline_markdown(deck: dict, lang: str) -> str:
    meta, slides = deck.get("meta", {}), deck.get("slides", [])
    zh = lang != "en"
    lines = [f"# {meta.get('title', '')} — {'课件大纲（待确认）' if zh else 'Outline (to confirm)'}", ""]
    info = " · ".join(x for x in [meta.get("subject"), meta.get("grade"),
                                  (f"{meta.get('total_minutes'):g} {'分钟' if zh else 'min'}" if meta.get("total_minutes") else "")] if x)
    if info:
        lines += [info, ""]
    if meta.get("storyline"):
        lines += [("**讲课主线：**" if zh else "**Storyline:** ") + meta["storyline"], ""]
    for i, s in enumerate(slides, 1):
        goal = f" — {s['goal']}" if s.get("goal") else ""
        lines.append(f"{i}. [{s.get('type')}] {s.get('title', '')}{goal}")
    lines += ["", ("确认方法：在备课助手里打开这节课，点“确认”；或直接告诉助手要改哪里。"
                   if zh else "To confirm: open this lesson in Lesson Deck Agent and click Confirm, or tell the assistant what to change.")]
    return "\n".join(lines) + "\n"


def report_markdown(deck: dict, files: list[str], issues: list[str], usage: int, lang: str) -> str:
    meta, slides = deck.get("meta", {}), deck.get("slides", [])
    zh = lang != "en"
    total = sum(float(s.get("minutes") or 0) for s in slides)
    lines = [f"# {meta.get('title', '')} — {'备课报告' if zh else 'Lesson report'}", "",
             (f"共 {len(slides)} 页，约 {total:g} 分钟。" if zh else f"{len(slides)} slides, about {total:g} minutes."), ""]
    if meta.get("storyline"):
        lines += [("**讲课主线：**" if zh else "**Storyline:** ") + meta["storyline"], ""]
    lines.append("## " + ("文件" if zh else "Files"))
    lines += [f"- {f}" for f in files]
    lines += ["", "## " + ("自检发现的问题" if zh else "Issues found by the self-check")]
    lines += [f"- {x}" for x in issues] or ["- " + ("无" if zh else "None")]
    lines += ["", "## " + ("请老师核实" if zh else "Please verify"),
              "- " + ("课件中的事实、数据、名称和题目答案；生成内容是草稿，需要老师把关。"
                      if zh else "Facts, figures, names and quiz answers; the deck is a draft for the teacher to check.")]
    lines += ["", ("本次用量：约 " if zh else "Usage: about ") + f"{usage:,} tokens"]
    return "\n".join(lines) + "\n"


def move_item_to_done(layout: Layout, name: str, dest_folder: Path, lang: str) -> None:
    src = layout.inbox / name
    if not src.exists():
        return
    target = unique(dest_folder / ("资料" if lang != "en" else "Materials"))
    target.parent.mkdir(parents=True, exist_ok=True)
    shutil.move(str(src), str(target))
