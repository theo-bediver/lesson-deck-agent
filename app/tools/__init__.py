"""Tools the agent can call. Each tool = a JSON Schema (for the model) + a Python function (does the work)."""
from __future__ import annotations

import json
import re
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable

from ..i18n import norm, t
from ..memory import CATEGORIES, Memory
from ..session import Session
from .files import IMG_EXT, read_document
from .render_card import render_card
from .render_pptx import render_deck
from .spec import SLIDE_TYPES, missing_teaching, validate_slide
from .template import inspect_template


@dataclass
class Ctx:
    workspace: Path
    session: Session
    memory: Memory
    emit: Callable[[dict], None] = field(default=lambda e: None)
    ui_lang: str = "zh"
    done_dir: Path | None = None          # where finished decks go (default: <workspace>/output)
    mode: str = "chat"                    # chat | outline | generate | plan  (the last three are unattended)
    item: str = ""                        # inbox item this session belongs to
    on_rendered: Callable[[list, list], None] | None = None
    on_info_needed: Callable[[list], None] | None = None
    on_new_item: Callable[[str, str], str] | None = None

    @property
    def uploads(self) -> Path:
        return self.workspace / "uploads"

    def resolve(self, rel: str) -> Path:
        """Only files inside the workspace may be accessed."""
        p = (self.workspace / rel).resolve() if not Path(rel).is_absolute() else Path(rel).resolve()
        if not str(p).startswith(str(self.workspace.resolve())):
            raise ValueError("Only files inside the lesson workspace can be read.")
        if not p.exists():
            cand = self.uploads / Path(rel).name
            if cand.exists():
                return cand
            raise FileNotFoundError(f"File not found: {rel}. Call list_files to see what is available.")
        return p


REGISTRY: dict[str, dict[str, Any]] = {}


def tool(name: str, description: str, properties: dict, required: list[str] | None = None):
    def deco(fn):
        REGISTRY[name] = {"fn": fn, "schema": {"type": "function", "function": {
            "name": name, "description": description,
            "parameters": {"type": "object", "properties": properties, "required": required or []}}}}
        return fn
    return deco


def schemas() -> list[dict]:
    return [v["schema"] for v in REGISTRY.values()]


# Tools allowed in each unattended phase (chat mode allows everything except the unattended-only tools)
PHASE_TOOLS = {
    "outline": {"list_files", "read_document", "inspect_template", "set_outline", "view_deck", "request_info", "remember",
                "list_skills"},
    "plan": {"list_files", "read_document", "create_inbox_item", "list_inbox"},
}
UNATTENDED_ONLY = {"request_info", "create_inbox_item", "list_inbox"}


def allowed(name: str, ctx: Ctx) -> bool:
    if ctx.mode in PHASE_TOOLS:
        return name in PHASE_TOOLS[ctx.mode]
    if ctx.mode == "chat":
        return name not in UNATTENDED_ONLY
    return name not in {"create_inbox_item", "list_inbox"}  # generate phase


def schemas_for(ctx: Ctx) -> list[dict]:
    return [v["schema"] for k, v in REGISTRY.items() if allowed(k, ctx)]


def dispatch(name: str, args: dict, ctx: Ctx) -> dict:
    if name not in REGISTRY:
        return {"error": f"There is no tool named {name}."}
    if not allowed(name, ctx):
        return {"error": f"{name} is not available in this phase ({ctx.mode})."}
    try:
        return REGISTRY[name]["fn"](ctx, **args)
    except TypeError as e:
        return {"error": f"Bad arguments: {e}"}
    except Exception as e:  # noqa: BLE001 - tool errors go back to the model so it can fix them
        return {"error": f"{type(e).__name__}: {e}"}


# ---------------- files ----------------
@tool("list_files", "List files the teacher uploaded (course requirements, textbook pages, templates, images).", {})
def list_files(ctx: Ctx) -> dict:
    rows = []
    for p in sorted(ctx.uploads.glob("*")):
        if p.is_file():
            ext = p.suffix.lower()
            kind = "template/deck" if ext == ".pptx" else ("image" if ext in IMG_EXT else "document")
            rows.append({"path": f"uploads/{p.name}", "kind": kind, "kb": round(p.stat().st_size / 1024)})
    return {"files": rows} if rows else {"files": [], "note": "No files uploaded yet."}


@tool("read_document", "Read an uploaded document (txt/md/docx/pdf/pptx). Long documents are read in chunks.",
      {"path": {"type": "string", "description": "e.g. uploads/requirements.docx"},
       "offset": {"type": "integer", "description": "character offset to start from, default 0"}}, ["path"])
def t_read_document(ctx: Ctx, path: str, offset: int = 0) -> dict:
    return read_document(ctx.resolve(path), int(offset or 0))


@tool("inspect_template", "Inspect the teacher's PPT template: aspect ratio, layouts, theme colours/fonts, and which layouts will be used.",
      {"path": {"type": "string", "description": "e.g. uploads/my-template.pptx"}}, ["path"])
def t_inspect_template(ctx: Ctx, path: str) -> dict:
    p = ctx.resolve(path)
    if p.suffix.lower() != ".pptx":
        return {"error": "The template must be a .pptx file (ask the teacher to re-save an old .ppt as .pptx)."}
    return inspect_template(p)


# ---------------- deck draft ----------------
@tool("set_outline",
      "Set the deck outline. Replaces any previous draft. slides only need type and title (plus the goal of each slide); "
      "write the full content afterwards with write_slides in batches.",
      {"title": {"type": "string", "description": "lesson topic"},
       "subject": {"type": "string"}, "grade": {"type": "string"},
       "language": {"type": "string", "enum": ["zh", "en"], "description": "language of the slides and notes"},
       "total_minutes": {"type": "number", "description": "total time for this lesson / segment (minutes)"},
       "storyline": {"type": "string", "description": "one-sentence storyline that ties the parts together (≤80 units)"},
       "template": {"type": "string", "description": "template path; leave empty for the built-in theme"},
       "slides": {"type": "array", "items": {"type": "object", "properties": {
           "type": {"type": "string", "enum": list(SLIDE_TYPES)}, "title": {"type": "string"}, "goal": {"type": "string"}},
           "required": ["type", "title"]}}},
      ["title", "slides"])
def t_set_outline(ctx: Ctx, title: str, slides: list, subject: str = "", grade: str = "", language: str = "",
                  total_minutes: float = 0, storyline: str = "", template: str = "") -> dict:
    if not slides:
        return {"error": "slides must not be empty"}
    bad = [f"slide {i + 1}: type '{s.get('type')}' is not supported" for i, s in enumerate(slides) if s.get("type") not in SLIDE_TYPES]
    if bad:
        return {"error": "; ".join(bad)}
    if template:
        ctx.resolve(template)
    ctx.session.deck = {"meta": {"title": title, "subject": subject, "grade": grade, "language": norm(language or ctx.ui_lang),
                                 "total_minutes": total_minutes, "storyline": storyline, "template": template},
                        "slides": [{"type": s["type"], "title": s["title"], "goal": s.get("goal", ""), "_draft": True} for s in slides]}
    ctx.session.title = title
    ctx.session.save()
    ctx.emit({"type": "deck", "deck": ctx.session.deck})
    return {"ok": True, "pages": len(slides),
            "next": "Show the outline to the teacher. After confirmation, write full slides with write_slides (3-6 per call), then call render_deck."}


@tool("write_slides",
      "Write or replace the full content of some slides. Each item needs `index` (1-based slide number) and all fields "
      "for its type (see 'Slide types' in the system prompt). Set insert_after=true to insert a new slide after `index`.",
      {"slides": {"type": "array", "items": {"type": "object"}, "description": "slide objects, each with index and type"}},
      ["slides"])
def t_write_slides(ctx: Ctx, slides: list) -> dict:
    deck = ctx.session.deck
    if not deck.get("slides"):
        return {"error": "No outline yet. Call set_outline first."}
    errors, done = [], []
    for s in sorted(slides, key=lambda x: int(x.get("index", 0))):
        try:
            idx = int(s.pop("index")) - 1
        except (KeyError, ValueError, TypeError):
            errors.append("Every slide needs an `index` (1-based slide number).")
            continue
        insert = bool(s.pop("insert_after", False))
        errs = validate_slide(idx, s)
        if errs:
            errors += errs
            continue
        if insert:
            deck["slides"].insert(idx + 1, s)
            done.append(idx + 2)
        elif 0 <= idx < len(deck["slides"]):
            deck["slides"][idx] = s
            done.append(idx + 1)
        elif idx == len(deck["slides"]):
            deck["slides"].append(s)
            done.append(idx + 1)
        else:
            errors.append(f"Slide {idx + 1} is out of range (the deck has {len(deck['slides'])} slides).")
    ctx.session.save()
    ctx.emit({"type": "deck", "deck": deck})
    drafts = [i + 1 for i, s in enumerate(deck["slides"]) if s.get("_draft")]
    res: dict[str, Any] = {"written": done, "total_pages": len(deck["slides"]), "still_empty": drafts}
    if errors:
        res["errors"] = errors
        res["fix"] = "Fix these slides as described and call write_slides again."
    return res


@tool("delete_slides", "Delete slides.", {"pages": {"type": "array", "items": {"type": "integer"}, "description": "1-based slide numbers"}}, ["pages"])
def t_delete_slides(ctx: Ctx, pages: list) -> dict:
    deck = ctx.session.deck
    drop = set(pages)
    deck["slides"] = [s for i, s in enumerate(deck.get("slides", []), 1) if i not in drop]
    ctx.session.save()
    ctx.emit({"type": "deck", "deck": deck})
    return {"ok": True, "total_pages": len(deck["slides"])}


@tool("view_deck", "View the current draft: each slide's type, title, whether it is written, and its minutes.", {})
def t_view_deck(ctx: Ctx) -> dict:
    deck = ctx.session.deck
    rows = [{"page": i + 1, "type": s.get("type"), "title": s.get("title"), "done": not s.get("_draft"),
             "minutes": s.get("minutes")} for i, s in enumerate(deck.get("slides", []))]
    return {"meta": deck.get("meta"), "slides": rows}


def _safe(name: str) -> str:
    return re.sub(r"[^\w一-鿿\- ]+", "", name).strip()[:40] or "lesson"


@tool("render_deck", "Build the PPT (with speaker notes) and the one-page lesson flow card, and check the layout. Call after every slide is written.", {})
def t_render_deck(ctx: Ctx) -> dict:
    deck = ctx.session.deck
    slides = deck.get("slides", [])
    if not slides:
        return {"error": "The draft is empty."}
    drafts = [i + 1 for i, s in enumerate(slides) if s.get("_draft")]
    if drafts:
        return {"error": f"These slides have no content yet: {drafts}. Call write_slides first."}
    meta = deck.get("meta", {})
    lang = norm(meta.get("language") or ctx.ui_lang)
    tpl = ctx.resolve(meta["template"]) if meta.get("template") else None
    name = _safe(meta.get("title") or t("deck_default", lang))
    folder = (ctx.done_dir or ctx.workspace / "output") / name
    folder.mkdir(parents=True, exist_ok=True)
    pptx_path, card_path = folder / f"{name}.pptx", folder / t("card_file", lang)
    issues, layouts = render_deck(deck, tpl, pptx_path, ctx.workspace, lang)
    render_card(deck, card_path, lang)
    miss = missing_teaching(slides)
    if miss:
        issues.append(f"These slides lack key_point or transition: {miss}")
    total = sum(float(s.get("minutes") or 0) for s in slides)
    want = float(meta.get("total_minutes") or 0)
    if want and abs(total - want) > max(3, want * 0.15):
        issues.append(f"Slide minutes add up to {total:g}, but the plan is {want:g} minutes. Adjust `minutes`.")
    rel = [str(p.relative_to(ctx.workspace)).replace("\\", "/") for p in (pptx_path, card_path)]
    ctx.session.outputs = rel
    ctx.session.save()
    if ctx.on_rendered:
        ctx.on_rendered(rel, issues)
    ctx.emit({"type": "files", "files": rel})
    return {"files": rel, "layouts_used": layouts, "issues": issues,
            "next": "If there are issues, fix those slides and render again; otherwise tell the teacher the files are ready and ask them to check."}


# ---------------- memory ----------------
@tool("remember",
      "Remember a durable fact the teacher stated that will matter for future lessons (subject/grade, style preferences, "
      "preferred template, teaching habits, corrections). Not this lesson's content. Write it in the teacher's language.",
      {"text": {"type": "string", "description": "one sentence, e.g. 'Teaches Year 7 biology; likes minimal slides, ≤4 bullets'"},
       "category": {"type": "string", "enum": list(CATEGORIES)}}, ["text", "category"])
def t_remember(ctx: Ctx, text: str, category: str) -> dict:
    item = ctx.memory.add(text, category, source="agent")
    ctx.emit({"type": "memory", "item": item})
    return {"ok": True, "id": item["id"]}


@tool("forget", "Delete a memory item (when the teacher says it is wrong or no longer applies).", {"id": {"type": "string"}}, ["id"])
def t_forget(ctx: Ctx, id: str) -> dict:  # noqa: A002 - matches the schema field name
    return {"ok": ctx.memory.remove(id)}


# ---------------- unattended runs ----------------
@tool("request_info",
      "Unattended runs only: the teacher is not present and essential information is missing (and not in memory). "
      "Record the questions for the teacher instead of guessing, then finish.",
      {"questions": {"type": "array", "items": {"type": "string"}, "description": "1-3 short questions in the teacher's language"}},
      ["questions"])
def t_request_info(ctx: Ctx, questions: list) -> dict:
    qs = [str(q).strip() for q in questions if str(q).strip()][:3]
    if not qs:
        return {"error": "questions must not be empty"}
    if ctx.on_info_needed:
        ctx.on_info_needed(qs)
    return {"ok": True, "next": "Stop here and reply with one short sentence."}


@tool("list_inbox", "Weekly planning only: list lessons already waiting in the inbox, to avoid duplicates.", {})
def t_list_inbox(ctx: Ctx) -> dict:
    from ..workspace import Layout
    lay = Layout.ensure(ctx.workspace, ctx.ui_lang)
    return {"inbox": [p.name for p in sorted(lay.inbox.iterdir()) if not p.name.startswith(".")],
            "done": [p.name for p in sorted(lay.done.iterdir()) if p.is_dir()][-30:]}


@tool("create_inbox_item",
      "Weekly planning only: create one lesson to prepare in the inbox, with a task description the outline phase will read.",
      {"name": {"type": "string", "description": "folder name, e.g. '2026-12-15 Viruses' or '2026-12-15 病毒'"},
       "task": {"type": "string", "description": "plain-language task: subject, grade, topic, textbook pages, duration, language, special requests"}},
      ["name", "task"])
def t_create_inbox_item(ctx: Ctx, name: str, task: str) -> dict:
    if not ctx.on_new_item:
        return {"error": "Not available here."}
    return {"ok": True, "created": ctx.on_new_item(name, task)}


def preview(result: dict) -> str:
    s = json.dumps(result, ensure_ascii=False)
    return s if len(s) < 200 else s[:200] + "…"
