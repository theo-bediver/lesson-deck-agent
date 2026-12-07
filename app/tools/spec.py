"""课件草稿（DeckSpec）的格式与校验。

关键思路：模型能力越弱，越要把“怎么才算合格”写成程序检查。
每页的字数、条数都有上限，超了就把具体错误退回给模型，让它自己改。
"""
from __future__ import annotations

import math


def width(s: str) -> float:
    """按“汉字宽度”计算的文本宽度：汉字算 1，英文数字算 0.55。"""
    return sum(1.0 if ord(c) > 0x2E80 else 0.55 for c in str(s))


# 每种页面：必填字段、可选字段、给模型看的说明
SLIDE_TYPES: dict[str, dict] = {
    "title": {"req": ["title"], "opt": ["subtitle"], "doc": "封面。title=课题，subtitle=学科·年级·授课人等"},
    "section": {"req": ["title"], "opt": ["subtitle"], "doc": "章节过渡页，如“一、病毒的结构”"},
    "bullets": {"req": ["title", "bullets"], "opt": ["emphasis", "image"],
                "doc": "要点页。bullets 1–6 条，每条≤40字；emphasis=一句重点结论(≤30字)；image=uploads 里的图片路径"},
    "two_column": {"req": ["title", "left_heading", "left_bullets", "right_heading", "right_bullets"], "opt": [],
                   "doc": "左右对比页。每边 1–5 条，每条≤28字"},
    "question": {"req": ["title", "question"], "opt": ["hint", "answer"],
                 "doc": "课堂提问页。question≤60字，hint≤40字，answer 只写进备注"},
    "steps": {"req": ["title", "steps"], "opt": ["caption"],
              "doc": "流程/步骤页。steps 2–6 个 {name≤8字, desc≤30字}；caption≤40字"},
    "quiz": {"req": ["title", "questions"], "opt": [],
             "doc": "小测验页。questions 1–2 道 {q≤60字, options 2–4 个各≤20字, answer=正确选项序号(从0开始), explain≤60字}"},
    "summary": {"req": ["title", "points"], "opt": [], "doc": "小结页。points 2–6 条，每条≤40字"},
}

TEACH_FIELDS = {
    "minutes": "这一页大约讲几分钟（数字）",
    "key_point": "老师要讲清楚的一句话（≤60字）",
    "activity": "学生在做什么（≤40字）",
    "transition": "过渡到下一页的那句话（≤60字）",
    "notes_extra": "其他备注，如追问、板书、易错点（≤300字）",
}

LIMITS = {"title": 26, "subtitle": 40, "emphasis": 30, "question": 60, "hint": 40, "caption": 40,
          "left_heading": 12, "right_heading": 12, "key_point": 60, "activity": 40, "transition": 60,
          "notes_extra": 300, "answer": 200}


def spec_doc() -> str:
    lines = ["每页都是一个 JSON 对象，type 取以下之一："]
    for t, d in SLIDE_TYPES.items():
        lines.append(f"- {t}：{d['doc']}")
    lines.append("每页（封面除外）还应填写讲课字段：" + "；".join(f"{k}={v}" for k, v in TEACH_FIELDS.items()))
    return "\n".join(lines)


def _len_err(i: int, field: str, val: str, limit: int) -> str | None:
    w = width(val)
    if w > limit:
        return f"第{i + 1}页 {field} 太长（约{math.ceil(w)}字，上限{limit}字），请精简或拆成两页。"
    return None


def validate_slide(i: int, s: dict) -> list[str]:
    errs: list[str] = []
    t = s.get("type")
    if t not in SLIDE_TYPES:
        return [f"第{i + 1}页 type「{t}」不支持，只能是：{', '.join(SLIDE_TYPES)}。"]
    for f in SLIDE_TYPES[t]["req"]:
        if not s.get(f):
            errs.append(f"第{i + 1}页（{t}）缺少字段 {f}。")
    for f, lim in LIMITS.items():
        if isinstance(s.get(f), str):
            e = _len_err(i, f, s[f], lim)
            if e:
                errs.append(e)

    def list_check(field: str, lo: int, hi: int, each: int) -> None:
        v = s.get(field)
        if v is None:
            return
        if not isinstance(v, list) or not all(isinstance(x, str) for x in v):
            errs.append(f"第{i + 1}页 {field} 必须是字符串列表。")
            return
        if not lo <= len(v) <= hi:
            errs.append(f"第{i + 1}页 {field} 有 {len(v)} 条，应为 {lo}–{hi} 条；太多就拆成两页。")
        for j, x in enumerate(v):
            if width(x) > each:
                errs.append(f"第{i + 1}页 {field} 第{j + 1}条太长（上限{each}字）：{x[:20]}…")

    if t == "bullets":
        list_check("bullets", 1, 6, 40)
    if t == "two_column":
        list_check("left_bullets", 1, 5, 28)
        list_check("right_bullets", 1, 5, 28)
    if t == "summary":
        list_check("points", 2, 6, 40)
    if t == "steps":
        st = s.get("steps") or []
        if not isinstance(st, list) or not 2 <= len(st) <= 6:
            errs.append(f"第{i + 1}页 steps 应为 2–6 个。")
        else:
            for j, x in enumerate(st):
                if not isinstance(x, dict) or not x.get("name"):
                    errs.append(f"第{i + 1}页 steps 第{j + 1}项需要 name。")
                    continue
                if width(x["name"]) > 8:
                    errs.append(f"第{i + 1}页 步骤名「{x['name']}」超过 8 字。")
                if width(x.get("desc", "")) > 30:
                    errs.append(f"第{i + 1}页 步骤「{x['name']}」的说明超过 30 字。")
    if t == "quiz":
        qs = s.get("questions") or []
        if not isinstance(qs, list) or not 1 <= len(qs) <= 2:
            errs.append(f"第{i + 1}页 questions 应为 1–2 道；更多题目请分页。")
        else:
            for j, q in enumerate(qs):
                if not isinstance(q, dict):
                    errs.append(f"第{i + 1}页 第{j + 1}题格式不对。")
                    continue
                opts = q.get("options") or []
                if not q.get("q"):
                    errs.append(f"第{i + 1}页 第{j + 1}题缺少 q。")
                if not isinstance(opts, list) or not 2 <= len(opts) <= 4:
                    errs.append(f"第{i + 1}页 第{j + 1}题 options 应为 2–4 个。")
                elif any(width(o) > 20 for o in opts):
                    errs.append(f"第{i + 1}页 第{j + 1}题有选项超过 20 字。")
                a = q.get("answer")
                if not isinstance(a, int) or not (isinstance(opts, list) and 0 <= a < len(opts)):
                    errs.append(f"第{i + 1}页 第{j + 1}题 answer 必须是正确选项的序号（从 0 开始）。")
                if width(q.get("q", "")) > 60:
                    errs.append(f"第{i + 1}页 第{j + 1}题题干超过 60 字。")
    if t not in ("title",) and "minutes" in s and not isinstance(s["minutes"], (int, float)):
        errs.append(f"第{i + 1}页 minutes 必须是数字。")
    return errs


def missing_teaching(slides: list[dict]) -> list[int]:
    """返回缺少讲课字段（key_point / transition）的页码。"""
    return [i + 1 for i, s in enumerate(slides)
            if s.get("type") != "title" and not (s.get("key_point") and s.get("transition"))]


def notes_text(s: dict) -> str:
    parts = []
    if s.get("minutes"):
        parts.append(f"【约 {s['minutes']} 分钟】")
    if s.get("key_point"):
        parts.append("讲清楚：" + s["key_point"])
    if s.get("activity"):
        parts.append("学生活动：" + s["activity"])
    if s.get("type") == "question" and s.get("answer"):
        parts.append("参考答案：" + s["answer"])
    if s.get("type") == "quiz":
        for j, q in enumerate(s.get("questions") or []):
            try:
                ans = "ABCD"[q["answer"]]
            except (KeyError, IndexError, TypeError):
                ans = "?"
            parts.append(f"第{j + 1}题答案：{ans}。{q.get('explain', '')}")
    if s.get("notes_extra"):
        parts.append(s["notes_extra"])
    if s.get("transition"):
        parts.append("过渡语：“" + s["transition"].strip("“”\"") + "”")
    return "\n".join(parts)
