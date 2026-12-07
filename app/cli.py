"""Command-line entry for debugging: python -m app.cli (uses the saved settings or LESSON_AGENT_API_KEY)."""
from __future__ import annotations

import sys

from .agent import Agent
from .config import Settings, data_dir
from .llm import LLM
from .memory import Memory
from .session import Session
from .tools import Ctx


def show(ev: dict) -> None:
    t = ev["type"]
    if t == "tool":
        print(f"  · {ev['label']}")
    elif t == "tool_result" and not ev["ok"]:
        print(f"  ! {ev['preview']}")
    elif t == "assistant":
        print("\nAssistant: " + ev["text"] + "\n")
    elif t == "memory":
        print(f"  ✎ remembered: {ev['item']['text']}")
    elif t == "files":
        print("  ✓ files: " + ", ".join(ev["files"]))
    elif t == "error":
        print("  ✗ " + ev["text"])


def main() -> None:
    s = Settings.load()
    sess, mem = Session(data_dir() / "sessions"), Memory(data_dir() / "memory.json")
    agent = Agent(LLM(s), sess, mem, Ctx(workspace=s.ws(), session=sess, memory=mem, ui_lang=s.ui_lang()), emit=show)
    print(f"Model: {s.model} @ {s.base_url}\nWorkspace: {s.ws()}\nType q to quit. Put files in the uploads folder and mention them by name.")
    first = " ".join(sys.argv[1:])
    while True:
        text = first or input("Teacher: ").strip()
        first = ""
        if text in ("q", "quit", "exit"):
            break
        if text:
            agent.run(text)


if __name__ == "__main__":
    main()
