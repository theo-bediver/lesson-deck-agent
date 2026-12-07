"""Backend for the app UI. Listens on 127.0.0.1 only, so nobody else on the network can reach it."""
from __future__ import annotations

import json
import os
import queue
import re
import subprocess
import sys
import threading
from pathlib import Path

from fastapi import FastAPI, File, HTTPException, UploadFile
from fastapi.responses import FileResponse, HTMLResponse, StreamingResponse
from pydantic import BaseModel

from . import __version__
from .agent import Agent
from .config import PRESETS, Settings, data_dir
from .llm import LLM, LLMError
from .i18n import t
from .memory import Memory, category_labels
from .session import Session
from .tools import Ctx

WEB = Path(getattr(sys, "_MEIPASS", Path(__file__).parent.parent)) / "app" / "web"
app = FastAPI(title="Lesson Deck Agent")
_locks: dict[str, threading.Lock] = {}


def settings() -> Settings:
    return Settings.load()


def memory() -> Memory:
    return Memory(data_dir() / "memory.json")


def sessions_dir() -> Path:
    return data_dir() / "sessions"


def make_llm(s: Settings):
    if os.environ.get("LESSON_AGENT_FAKE"):  # demo / test mode, no network
        from tests.fake_llm import FakeTeacherLLM
        return FakeTeacherLLM()
    return LLM(s)


@app.get("/", response_class=HTMLResponse)
def index():
    return (WEB / "index.html").read_text(encoding="utf-8")


@app.get("/api/state")
def state():
    s = settings()
    return {"version": __version__, "settings": s.public(), "presets": PRESETS, "sessions": Session.list_all(sessions_dir()),
            "memory": memory().items, "categories": category_labels(s.ui_lang())}


class SettingsIn(BaseModel):
    provider: str
    base_url: str
    model: str
    api_key: str = ""
    workspace: str = ""
    language: str = ""


@app.post("/api/settings")
def save_settings(body: SettingsIn):
    s = settings()
    s.provider, s.base_url, s.model = body.provider, body.base_url.strip(), body.model.strip()
    if body.api_key.strip():
        s.api_key = body.api_key.strip()
    if body.workspace.strip():
        s.workspace = body.workspace.strip()
    if body.language in ("zh", "en", "auto"):
        s.language = body.language
    s.save()
    s.ws()
    return s.public()


@app.post("/api/test")
def test_connection():
    s = settings()
    try:
        out = make_llm(s).chat([{"role": "user", "content": "Reply with exactly: OK"}])
        return {"ok": True, "reply": out.get("content", "")[:50]}
    except LLMError as e:
        return {"ok": False, "error": str(e)}


@app.post("/api/session/new")
def new_session():
    sess = Session(sessions_dir())
    sess.save()
    return {"id": sess.id}


@app.get("/api/session/{sid}")
def get_session(sid: str):
    if not re.fullmatch(r"[\w\-]+", sid):
        raise HTTPException(400)
    sess = Session(sessions_dir(), sid)
    return {"id": sess.id, "title": sess.title, "history": sess.visible_history(), "deck": sess.deck, "outputs": sess.outputs}


@app.post("/api/upload")
async def upload(files: list[UploadFile] = File(...)):
    up = settings().ws() / "uploads"
    saved = []
    for f in files:
        name = Path(f.filename or "file").name
        stem, ext = Path(name).stem, Path(name).suffix
        target, k = up / name, 1
        while target.exists():
            target, k = up / f"{stem}({k}){ext}", k + 1
        target.write_bytes(await f.read())
        saved.append(target.name)
    return {"saved": saved}


class ChatIn(BaseModel):
    session_id: str
    text: str
    attachments: list[str] = []


@app.post("/api/chat")
def chat(body: ChatIn):
    if not re.fullmatch(r"[\w\-]+", body.session_id):
        raise HTTPException(400)
    lock = _locks.setdefault(body.session_id, threading.Lock())
    if not lock.acquire(blocking=False):
        raise HTTPException(409, "busy")
    q: queue.Queue = queue.Queue()

    def work():
        try:
            s = settings()
            sess = Session(sessions_dir(), body.session_id)
            mem = memory()
            ctx = Ctx(workspace=s.ws(), session=sess, memory=mem, ui_lang=s.ui_lang())
            try:
                llm = make_llm(s)
            except LLMError as e:
                q.put({"type": "error", "text": str(e)})
                return
            Agent(llm, sess, mem, ctx, emit=q.put).run(body.text, body.attachments)
            q.put({"type": "title", "text": sess.title})
        except Exception as e:  # noqa: BLE001
            q.put({"type": "error", "text": t("err_program", settings().ui_lang()) + f"{type(e).__name__}: {e}"})
        finally:
            q.put({"type": "done"})
            lock.release()

    threading.Thread(target=work, daemon=True).start()

    def stream():
        while True:
            ev = q.get()
            yield "data: " + json.dumps(ev, ensure_ascii=False) + "\n\n"
            if ev["type"] == "done":
                break

    return StreamingResponse(stream(), media_type="text/event-stream")


class MemIn(BaseModel):
    text: str
    category: str = "teaching"


@app.post("/api/memory")
def add_memory(body: MemIn):
    return memory().add(body.text, body.category, source="teacher")


@app.delete("/api/memory/{item_id}")
def del_memory(item_id: str):
    return {"ok": memory().remove(item_id)}


def _ws_path(rel: str) -> Path:
    ws = settings().ws().resolve()
    p = (ws / rel).resolve()
    if not str(p).startswith(str(ws)) or not p.exists():
        raise HTTPException(404)
    return p


@app.get("/files/{rel:path}")
def get_file(rel: str):
    p = _ws_path(rel)
    return FileResponse(p, filename=p.name)


class OpenIn(BaseModel):
    path: str
    folder: bool = False


@app.post("/api/open")
def open_path(body: OpenIn):
    p = _ws_path(body.path) if body.path else settings().ws()
    target = p.parent if body.folder and p.is_file() else p
    if sys.platform.startswith("win"):
        if body.folder and p.is_file():
            subprocess.Popen(["explorer", "/select,", str(p)])
        else:
            os.startfile(str(target))  # type: ignore[attr-defined]
    elif sys.platform == "darwin":
        subprocess.Popen(["open", str(target)])
    else:
        subprocess.Popen(["xdg-open", str(target)])
    return {"ok": True}


class LangIn(BaseModel):
    language: str


@app.post("/api/language")
def set_language(body: LangIn):
    s = settings()
    if body.language in ("zh", "en", "auto"):
        s.language = body.language
        s.save()
    return {"language": s.language, "categories": category_labels(s.ui_lang())}
