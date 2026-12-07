"""Deck draft (DeckSpec) format and validation.

Key idea: the weaker the model, the more "what counts as good enough" must be checked by code.
Every field has a length/count limit; violations go back to the model as concrete errors to fix.

Lengths are measured in width units: one Chinese character = 1, one Latin letter/digit ≈ 0.55.
"""
from __future__ import annotations

import math

from ..i18n import t


def width(s: str) -> float:
    return sum(1.0 if ord(c) > 0x2E80 else 0.55 for c in str(s))


SLIDE_TYPES: dict[str, dict] = {
    "title": {"req": ["title"], "opt": ["subtitle"], "doc": "Cover. title = lesson topic; subtitle = subject, grade, teacher"},
    "section": {"req": ["title"], "opt": ["subtitle"], "doc": "Section divider, e.g. 'Part 1: Structure of viruses'"},
    "bullets": {"req": ["title", "bullets"], "opt": ["emphasis", "image"],
                "doc": "Key points. bullets: 1-6 items, each ≤40 units; emphasis: one key takeaway ≤30 units; image: path of an uploaded image"},
    "two_column": {"req": ["title", "left_heading", "left_bullets", "right_heading", "right_bullets"], "opt": [],
                   "doc": "Side-by-side comparison. 1-5 items per side, each ≤28 units"},
    "question": {"req": ["title", "question"], "opt": ["hint", "answer"],
                 "doc": "Class question. question ≤60 units, hint ≤40 units; answer goes into the speaker notes only"},
    "steps": {"req": ["title", "steps"], "opt": ["caption"],
              "doc": "Process / steps. steps: 2-6 items {name ≤8 units, desc ≤30 units}; caption ≤40 units"},
    "quiz": {"req": ["title", "questions"], "opt": [],
             "doc": "Quiz. questions: 1-2 items {q ≤60 units, options: 2-4 each ≤20 units, answer: index of the correct option (0-based), explain ≤60 units}"},
    "summary": {"req": ["title", "points"], "opt": [], "doc": "Summary. points: 2-6 items, each ≤40 units"},
}

TEACH_FIELDS = {
    "minutes": "about how many minutes this slide takes (number)",
    "key_point": "the one thing the teacher must make clear (≤60 units)",
    "activity": "what students do (≤40 units)",
    "transition": "the sentence that leads into the next slide (≤60 units)",
    "notes_extra": "other notes: follow-up questions, board work, common mistakes (≤300 units)",
}

LIMITS = {"title": 26, "subtitle": 40, "emphasis": 30, "question": 60, "hint": 40, "caption": 40,
          "left_heading": 12, "right_heading": 12, "key_point": 60, "activity": 40, "transition": 60,
          "notes_extra": 300, "answer": 200}


def spec_doc() -> str:
    lines = ["Each slide is a JSON object whose `type` is one of:"]
    for k, d in SLIDE_TYPES.items():
        lines.append(f"- {k}: {d['doc']}")
    lines.append("Every slide except the cover also needs the teaching fields: " +
                 "; ".join(f"{k} = {v}" for k, v in TEACH_FIELDS.items()))
    lines.append("Length unit: one Chinese character = 1, one Latin letter ≈ 0.55 (so 40 units ≈ 70 English characters).")
    return "\n".join(lines)


def _len_err(i: int, field: str, val: str, limit: int) -> str | None:
    w = width(val)
    if w > limit:
        return f"Slide {i + 1}: {field} is too long (~{math.ceil(w)} units, limit {limit}). Shorten it or split the slide."
    return None


def validate_slide(i: int, s: dict) -> list[str]:
    errs: list[str] = []
    kind = s.get("type")
    if kind not in SLIDE_TYPES:
        return [f"Slide {i + 1}: type '{kind}' is not supported. Use one of: {', '.join(SLIDE_TYPES)}."]
    for f in SLIDE_TYPES[kind]["req"]:
        if not s.get(f):
            errs.append(f"Slide {i + 1} ({kind}): missing field '{f}'.")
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
            errs.append(f"Slide {i + 1}: {field} must be a list of strings.")
            return
        if not lo <= len(v) <= hi:
            errs.append(f"Slide {i + 1}: {field} has {len(v)} items, expected {lo}-{hi}; split into two slides if needed.")
        for j, x in enumerate(v):
            if width(x) > each:
                errs.append(f"Slide {i + 1}: {field} item {j + 1} is too long (limit {each} units): {x[:24]}…")

    if kind == "bullets":
        list_check("bullets", 1, 6, 40)
    if kind == "two_column":
        list_check("left_bullets", 1, 5, 28)
        list_check("right_bullets", 1, 5, 28)
    if kind == "summary":
        list_check("points", 2, 6, 40)
    if kind == "steps":
        st = s.get("steps") or []
        if not isinstance(st, list) or not 2 <= len(st) <= 6:
            errs.append(f"Slide {i + 1}: steps must have 2-6 items.")
        else:
            for j, x in enumerate(st):
                if not isinstance(x, dict) or not x.get("name"):
                    errs.append(f"Slide {i + 1}: step {j + 1} needs a name.")
                    continue
                if width(x["name"]) > 8:
                    errs.append(f"Slide {i + 1}: step name '{x['name']}' exceeds 8 units.")
                if width(x.get("desc", "")) > 30:
                    errs.append(f"Slide {i + 1}: description of step '{x['name']}' exceeds 30 units.")
    if kind == "quiz":
        qs = s.get("questions") or []
        if not isinstance(qs, list) or not 1 <= len(qs) <= 2:
            errs.append(f"Slide {i + 1}: questions must have 1-2 items; put more questions on another slide.")
        else:
            for j, q in enumerate(qs):
                if not isinstance(q, dict):
                    errs.append(f"Slide {i + 1}: question {j + 1} is malformed.")
                    continue
                opts = q.get("options") or []
                if not q.get("q"):
                    errs.append(f"Slide {i + 1}: question {j + 1} is missing 'q'.")
                if not isinstance(opts, list) or not 2 <= len(opts) <= 4:
                    errs.append(f"Slide {i + 1}: question {j + 1} needs 2-4 options.")
                elif any(width(o) > 20 for o in opts):
                    errs.append(f"Slide {i + 1}: question {j + 1} has an option longer than 20 units.")
                a = q.get("answer")
                if not isinstance(a, int) or not (isinstance(opts, list) and 0 <= a < len(opts)):
                    errs.append(f"Slide {i + 1}: question {j + 1} 'answer' must be the 0-based index of the correct option.")
                if width(q.get("q", "")) > 60:
                    errs.append(f"Slide {i + 1}: question {j + 1} text exceeds 60 units.")
    if kind != "title" and "minutes" in s and not isinstance(s["minutes"], (int, float)):
        errs.append(f"Slide {i + 1}: minutes must be a number.")
    return errs


def missing_teaching(slides: list[dict]) -> list[int]:
    """Slide numbers missing key_point or transition."""
    return [i + 1 for i, s in enumerate(slides)
            if s.get("type") != "title" and not (s.get("key_point") and s.get("transition"))]


def notes_text(s: dict, lang: str = "zh") -> str:
    parts = []
    if s.get("minutes"):
        parts.append(t("minutes", lang, m=f"{s['minutes']:g}" if isinstance(s["minutes"], (int, float)) else s["minutes"]))
    if s.get("key_point"):
        parts.append(t("key_point", lang) + s["key_point"])
    if s.get("activity"):
        parts.append(t("activity", lang) + s["activity"])
    if s.get("type") == "question" and s.get("answer"):
        parts.append(t("answer", lang) + s["answer"])
    if s.get("type") == "quiz":
        for j, q in enumerate(s.get("questions") or []):
            try:
                ans = "ABCD"[q["answer"]]
            except (KeyError, IndexError, TypeError):
                ans = "?"
            parts.append(t("quiz_answer", lang, n=j + 1, a=ans) + q.get("explain", ""))
    if s.get("notes_extra"):
        parts.append(s["notes_extra"])
    if s.get("transition"):
        q1, q2 = ("“", "”") if lang != "en" else ("“", "”")
        parts.append(t("transition", lang) + q1 + s["transition"].strip("“”\"") + q2)
    return "\n".join(parts)
