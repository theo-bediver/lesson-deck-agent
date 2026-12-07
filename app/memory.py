"""老师画像记忆：跨会话保存“稳定的习惯和偏好”，下次生成时注入提示词。

设计原则（和 Claude 的记忆规则一致）：
- 只记老师亲口说过的、以后还成立的事：学科、年级、风格偏好、常用模板、反复要求的修改。
- 不记一次性的任务细节，不记模型自己的推测。
- 老师能在界面上查看和删除每一条。
"""
from __future__ import annotations

import json
import time
import uuid
from pathlib import Path

CATEGORIES = {
    "profile": "身份与教学背景（学科、年级、学校类型）",
    "style": "课件风格偏好（简洁/丰富、字号、配色、每页字数）",
    "template": "常用模板",
    "teaching": "教学习惯（喜欢的环节、提问方式、互动方式、时长）",
    "correction": "老师纠正过的问题（以后要避免）",
}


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
            raise ValueError("记忆内容不能为空")
        if category not in CATEGORIES:
            category = "teaching"
        for it in self.items:  # 去重：同类别里完全一样或互相包含就更新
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
            return "（还没有关于这位老师的记忆。）"
        lines = []
        for cat, label in CATEGORIES.items():
            rows = [i for i in self.items if i["category"] == cat]
            if rows:
                lines.append(f"[{label}]")
                lines += [f"- ({i['id']}) {i['text']}" for i in rows]
        return "\n".join(lines)


REFLECT_PROMPT = """你是记忆整理员。下面是一位老师和备课助手的最新一轮对话。
请找出老师**亲口说出的、以后备课还会用到的**稳定信息，例如：学科和年级、喜欢的课件风格、常用模板、教学习惯、对生成结果的纠正（“以后不要……”）。
不要记录：这一节课的具体内容、一次性的要求、你自己的推测、已经在“已有记忆”里的内容。
只输出 JSON：{"items":[{"text":"…","category":"profile|style|template|teaching|correction"}]}，没有就输出 {"items":[]}。

已有记忆：
{memory}

最新对话：
{dialog}"""


def parse_reflection(text: str) -> list[dict]:
    """容错地从模型输出里取出 JSON。"""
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
