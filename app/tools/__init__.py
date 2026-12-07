"""Agent 可调用的工具。每个工具 = 一个 JSON Schema（给模型看）+ 一个 Python 函数（真正干活）。"""
from __future__ import annotations

import json
import re
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any, Callable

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

    @property
    def uploads(self) -> Path:
        return self.workspace / "uploads"

    def resolve(self, rel: str) -> Path:
        """只允许访问工作文件夹里的文件。"""
        p = (self.workspace / rel).resolve() if not Path(rel).is_absolute() else Path(rel).resolve()
        if not str(p).startswith(str(self.workspace.resolve())):
            raise ValueError("只能读取备课文件夹里的文件")
        if not p.exists():
            cand = self.uploads / Path(rel).name
            if cand.exists():
                return cand
            raise FileNotFoundError(f"找不到文件：{rel}。可以先调用 list_files 看看有哪些文件。")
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


def dispatch(name: str, args: dict, ctx: Ctx) -> dict:
    if name not in REGISTRY:
        return {"error": f"没有叫 {name} 的工具。"}
    try:
        return REGISTRY[name]["fn"](ctx, **args)
    except TypeError as e:
        return {"error": f"参数不对：{e}"}
    except Exception as e:  # noqa: BLE001 - 工具错误要返回给模型，让它自己修正
        return {"error": f"{type(e).__name__}: {e}"}


# ---------------- 文件 ----------------
@tool("list_files", "列出老师上传到备课文件夹的文件（课程要求、教材、模板、图片）。", {})
def list_files(ctx: Ctx) -> dict:
    rows = []
    for p in sorted(ctx.uploads.glob("*")):
        if p.is_file():
            kind = "模板/课件" if p.suffix.lower() == ".pptx" else ("图片" if p.suffix.lower() in IMG_EXT else "文档")
            rows.append({"path": f"uploads/{p.name}", "kind": kind, "kb": round(p.stat().st_size / 1024)})
    return {"files": rows} if rows else {"files": [], "note": "还没有上传文件。"}


@tool("read_document", "读取上传的文档内容（txt/md/docx/pdf/pptx）。长文档分段读取。",
      {"path": {"type": "string", "description": "文件路径，如 uploads/课程要求.docx"},
       "offset": {"type": "integer", "description": "从第几个字符开始读，默认 0"}}, ["path"])
def t_read_document(ctx: Ctx, path: str, offset: int = 0) -> dict:
    return read_document(ctx.resolve(path), int(offset or 0))


@tool("inspect_template", "分析老师上传的 PPT 模板：比例、版式、主题配色和字体，以及生成时会用哪些版式。",
      {"path": {"type": "string", "description": "模板路径，如 uploads/我的模板.pptx"}}, ["path"])
def t_inspect_template(ctx: Ctx, path: str) -> dict:
    p = ctx.resolve(path)
    if p.suffix.lower() != ".pptx":
        return {"error": "模板必须是 .pptx 文件（旧的 .ppt 请先在 PowerPoint 里另存为 .pptx）。"}
    return inspect_template(p)


# ---------------- 课件草稿 ----------------
@tool("set_outline",
      "确定课件大纲。会清空旧草稿。slides 只需写每页的 type 和 title（以及这一页要达成的 goal），具体内容之后用 write_slides 分批写。",
      {"title": {"type": "string", "description": "课题"},
       "subject": {"type": "string"}, "grade": {"type": "string"},
       "total_minutes": {"type": "number", "description": "这节课/这一段的总时长（分钟）"},
       "storyline": {"type": "string", "description": "一句话讲课主线，把各部分串起来（≤80字）"},
       "template": {"type": "string", "description": "模板路径；不用模板就留空"},
       "slides": {"type": "array", "items": {"type": "object", "properties": {
           "type": {"type": "string", "enum": list(SLIDE_TYPES)}, "title": {"type": "string"}, "goal": {"type": "string"}},
           "required": ["type", "title"]}}},
      ["title", "slides"])
def t_set_outline(ctx: Ctx, title: str, slides: list, subject: str = "", grade: str = "", total_minutes: float = 0,
                  storyline: str = "", template: str = "") -> dict:
    if not slides:
        return {"error": "slides 不能为空"}
    bad = [f"第{i + 1}页 type「{s.get('type')}」不支持" for i, s in enumerate(slides) if s.get("type") not in SLIDE_TYPES]
    if bad:
        return {"error": "；".join(bad)}
    if template:
        ctx.resolve(template)
    ctx.session.deck = {"meta": {"title": title, "subject": subject, "grade": grade, "total_minutes": total_minutes,
                                 "storyline": storyline, "template": template},
                        "slides": [{"type": s["type"], "title": s["title"], "goal": s.get("goal", ""), "_draft": True} for s in slides]}
    ctx.session.title = title
    ctx.session.save()
    ctx.emit({"type": "deck", "deck": ctx.session.deck})
    return {"ok": True, "pages": len(slides),
            "next": "用 write_slides 分批写每页完整内容（每次 3–6 页），全部写完后调用 render_deck。"}


@tool("write_slides",
      "写入或修改若干页的完整内容。每项必须带 index（从 1 开始的页码）和该页的全部字段。字段格式见系统提示里的“页面类型”。"
      "可以插入新页：设置 insert_after=true 会把这一页插到 index 之后。",
      {"slides": {"type": "array", "items": {"type": "object"}, "description": "页面对象列表，每个都有 index 和 type"}},
      ["slides"])
def t_write_slides(ctx: Ctx, slides: list) -> dict:
    deck = ctx.session.deck
    if not deck.get("slides"):
        return {"error": "还没有大纲，请先调用 set_outline。"}
    errors, done = [], []
    for s in sorted(slides, key=lambda x: int(x.get("index", 0))):
        try:
            idx = int(s.pop("index")) - 1
        except (KeyError, ValueError, TypeError):
            errors.append("每页都要有 index（页码，从 1 开始）。")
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
            errors.append(f"页码 {idx + 1} 超出范围（现在共 {len(deck['slides'])} 页）。")
    ctx.session.save()
    ctx.emit({"type": "deck", "deck": deck})
    drafts = [i + 1 for i, s in enumerate(deck["slides"]) if s.get("_draft")]
    res: dict[str, Any] = {"written": done, "total_pages": len(deck["slides"]), "still_empty": drafts}
    if errors:
        res["errors"] = errors
        res["fix"] = "请按错误提示修改这些页后重新 write_slides。"
    return res


@tool("delete_slides", "删除若干页。", {"pages": {"type": "array", "items": {"type": "integer"}, "description": "页码列表（从 1 开始）"}}, ["pages"])
def t_delete_slides(ctx: Ctx, pages: list) -> dict:
    deck = ctx.session.deck
    keep = [s for i, s in enumerate(deck.get("slides", []), 1) if i not in set(pages)]
    deck["slides"] = keep
    ctx.session.save()
    ctx.emit({"type": "deck", "deck": deck})
    return {"ok": True, "total_pages": len(keep)}


@tool("view_deck", "查看当前课件草稿（每页类型、标题、是否已写完、讲课字段是否齐全）。", {})
def t_view_deck(ctx: Ctx) -> dict:
    deck = ctx.session.deck
    rows = [{"page": i + 1, "type": s.get("type"), "title": s.get("title"), "done": not s.get("_draft"),
             "minutes": s.get("minutes")} for i, s in enumerate(deck.get("slides", []))]
    return {"meta": deck.get("meta"), "slides": rows}


def _safe(name: str) -> str:
    return re.sub(r"[^\w一-鿿\- ]+", "", name).strip()[:40] or "课件"


@tool("render_deck", "把草稿生成 PPT（含讲课备注）和一页纸讲课流程卡，并自动检查排版。所有页都写完后再调用。", {})
def t_render_deck(ctx: Ctx) -> dict:
    deck = ctx.session.deck
    slides = deck.get("slides", [])
    if not slides:
        return {"error": "草稿是空的。"}
    drafts = [i + 1 for i, s in enumerate(slides) if s.get("_draft")]
    if drafts:
        return {"error": f"这些页还没写内容：{drafts}。请先 write_slides。"}
    meta = deck.get("meta", {})
    tpl = ctx.resolve(meta["template"]) if meta.get("template") else None
    folder = ctx.workspace / "output" / _safe(meta.get("title", "课件"))
    folder.mkdir(parents=True, exist_ok=True)
    pptx_path, card_path = folder / f"{_safe(meta.get('title', '课件'))}.pptx", folder / "讲课流程卡.docx"
    issues, layouts = render_deck(deck, tpl, pptx_path, ctx.workspace)
    render_card(deck, card_path)
    miss = missing_teaching(slides)
    if miss:
        issues.append(f"这些页缺少讲课要点或过渡语：{miss}")
    total = sum(float(s.get("minutes") or 0) for s in slides)
    want = float(meta.get("total_minutes") or 0)
    if want and abs(total - want) > max(3, want * 0.15):
        issues.append(f"各页时间合计 {total:g} 分钟，与计划的 {want:g} 分钟相差较多，请调整 minutes。")
    rel = [str(p.relative_to(ctx.workspace)) for p in (pptx_path, card_path)]
    ctx.session.outputs = rel
    ctx.session.save()
    ctx.emit({"type": "files", "files": rel})
    return {"files": rel, "layouts_used": layouts, "issues": issues,
            "next": "有问题就修改对应页后重新 render_deck；没有问题就告诉老师文件已生成，并请他打开检查。"}


# ---------------- 记忆 ----------------
@tool("remember", "记住老师亲口说过、以后备课还会用到的稳定信息（学科年级、风格偏好、常用模板、教学习惯、纠正）。不要记这节课的具体内容。",
      {"text": {"type": "string", "description": "一句话，如“教七年级生物，喜欢简洁、每页不超过4条要点”"},
       "category": {"type": "string", "enum": list(CATEGORIES)}}, ["text", "category"])
def t_remember(ctx: Ctx, text: str, category: str) -> dict:
    item = ctx.memory.add(text, category, source="agent")
    ctx.emit({"type": "memory", "item": item})
    return {"ok": True, "id": item["id"]}


@tool("forget", "删除一条记忆（老师说某条不对或不要再用时）。", {"id": {"type": "string"}}, ["id"])
def t_forget(ctx: Ctx, id: str) -> dict:  # noqa: A002 - 与 schema 字段名一致
    return {"ok": ctx.memory.remove(id)}


def preview(result: dict) -> str:
    s = json.dumps(result, ensure_ascii=False)
    return s if len(s) < 200 else s[:200] + "…"
