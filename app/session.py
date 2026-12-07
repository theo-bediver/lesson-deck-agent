"""一次备课会话：对话记录 + 正在制作的课件草稿。保存在本机，可随时继续。"""
from __future__ import annotations

import json
import time
import uuid
from pathlib import Path


class Session:
    def __init__(self, folder: Path, sid: str | None = None):
        self.folder = folder
        self.folder.mkdir(parents=True, exist_ok=True)
        self.id = sid or time.strftime("%Y%m%d-%H%M%S-") + uuid.uuid4().hex[:4]
        self.messages: list[dict] = []
        self.deck: dict = {"meta": {}, "slides": []}
        self.outputs: list[str] = []
        self.title = "新的备课"
        p = self.path
        if sid and p.exists():
            d = json.loads(p.read_text(encoding="utf-8"))
            self.messages, self.deck = d.get("messages", []), d.get("deck", self.deck)
            self.outputs, self.title = d.get("outputs", []), d.get("title", self.title)

    @property
    def path(self) -> Path:
        return self.folder / f"{self.id}.json"

    def save(self) -> None:
        d = {"id": self.id, "title": self.title, "messages": self.messages, "deck": self.deck, "outputs": self.outputs,
             "updated": time.strftime("%Y-%m-%d %H:%M")}
        self.path.write_text(json.dumps(d, ensure_ascii=False), encoding="utf-8")

    def visible_history(self) -> list[dict]:
        """给界面显示的对话（隐藏工具细节）。"""
        out = []
        for m in self.messages:
            if m["role"] == "user":
                out.append({"role": "user", "text": m.get("display", m["content"])})
            elif m["role"] == "assistant" and m.get("content"):
                out.append({"role": "assistant", "text": m["content"]})
        return out

    @staticmethod
    def list_all(folder: Path) -> list[dict]:
        rows = []
        for p in sorted(folder.glob("*.json"), reverse=True):
            try:
                d = json.loads(p.read_text(encoding="utf-8"))
                rows.append({"id": d["id"], "title": d.get("title", ""), "updated": d.get("updated", "")})
            except (OSError, json.JSONDecodeError, KeyError):
                continue
        return rows
