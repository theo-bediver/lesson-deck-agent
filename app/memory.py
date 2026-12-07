"""Teacher memory: durable habits and preferences kept across sessions and injected into the prompt.

Rules (same spirit as Claude's memory):
- Only keep things the teacher actually said that will still hold next time: subject, grade,
  style preferences, preferred templates, repeated corrections.
- Never keep one-off task details or the model's own guesses.
- The teacher can see and delete every item in the app.
"""
from __future__ import annotations

import json
import time
import uuid
from pathlib import Path

from .i18n import t

CATEGORIES = ("profile", "style", "template", "teaching", "correction")
CATEGORY_DESC = {  # for the model
    "profile": "background (subject, grade, school type)",
    "style": "slide style preferences",
    "template": "preferred templates",
    "teaching": "teaching habits",
    "correction": "corrections to avoid repeating",
}


def category_labels(lang: str) -> dict[str, str]:
    return {c: t("cat_" + c, lang) for c in CATEGORIES}


class Memory:
    def __init__(self, path: Path):
        self.path = path
        self.items: list[dict] = []
        if path.exists():
            try:
                self.items = json.loads(path.read_text(encoding="utf-8")).get("items", [])
            except (OSError, json.JSONDecodeError):
                self.items = []

    def save(self) -> None:
        self.path.write_text(json.dumps({"items": self.items}, ensure_ascii=False, indent=2), encoding="utf-8")

    def add(self, text: str, category: str = "teaching", source: str = "agent") -> dict:
        text = text.strip()
        if not text:
            raise ValueError("memory text is empty")
        if category not in CATEGORIES:
            category = "teaching"
        for it in self.items:  # de-duplicate: same category and one text contains the other
            if it["category"] == category and (it["text"] in text or text in it["text"]):
                it["text"] = text if len(text) >= len(it["text"]) else it["text"]
                it["updated"] = time.strftime("%Y-%m-%d")
                self.save()
                return it
        item = {"id": uuid.uuid4().hex[:8], "text": text, "category": category, "source": source,
                "updated": time.strftime("%Y-%m-%d")}
        self.items.append(item)
        self.save()
        return item

    def remove(self, item_id: str) -> bool:
        n = len(self.items)
        self.items = [i for i in self.items if i["id"] != item_id]
        self.save()
        return len(self.items) < n

    def as_prompt(self) -> str:
        if not self.items:
            return "(Nothing remembered about this teacher yet.)"
        lines = []
        for cat in CATEGORIES:
            rows = [i for i in self.items if i["category"] == cat]
            if rows:
                lines.append(f"[{CATEGORY_DESC[cat]}]")
                lines += [f"- ({i['id']}) {i['text']}" for i in rows]
        return "\n".join(lines)


REFLECT_PROMPT = """You maintain a teacher's memory for a lesson-planning assistant. Below is the latest exchange.
Extract only durable facts the teacher stated themselves that will matter for future lessons:
subject and grade, preferred slide style, preferred templates, teaching habits, corrections ("don't do X again").
Do NOT record: this lesson's specific content, one-off requests, your own guesses, or anything already in memory.
Write each item in the teacher's own language.
Output JSON only: {"items":[{"text":"...","category":"profile|style|template|teaching|correction"}]}, or {"items":[]} if none.

Existing memory:
{memory}

Latest exchange:
{dialog}"""


def parse_reflection(text: str) -> list[dict]:
    """Pull the JSON object out of the model output, tolerating extra text."""
    s, e = text.find("{"), text.rfind("}")
    if s < 0 or e < 0:
        return []
    try:
        data = json.loads(text[s:e + 1])
    except json.JSONDecodeError:
        return []
    out = []
    for it in data.get("items", []):
        if isinstance(it, dict) and isinstance(it.get("text"), str) and it["text"].strip():
            out.append({"text": it["text"].strip()[:200], "category": it.get("category", "teaching")})
    return out[:5]
