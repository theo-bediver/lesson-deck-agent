"""命令行调试入口：python -m app.cli  （用设置里的模型，或环境变量 LESSON_AGENT_API_KEY）。"""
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
        print("\n助手：" + ev["text"] + "\n")
    elif t == "memory":
        print(f"  ✎ 记住：{ev['item']['text']}")
    elif t == "files":
        print("  ✓ 生成：" + "，".join(ev["files"]))
    elif t == "error":
        print("  ✗ " + ev["text"])


def main() -> None:
    s = Settings.load()
    sess, mem = Session(data_dir() / "sessions"), Memory(data_dir() / "memory.json")
    agent = Agent(LLM(s), sess, mem, Ctx(workspace=s.ws(), session=sess, memory=mem), emit=show)
    print(f"模型：{s.model} @ {s.base_url}\n备课文件夹：{s.ws()}\n输入 q 退出。把文件放进 uploads 文件夹后可以直接提到它。")
    first = " ".join(sys.argv[1:])
    while True:
        text = first or input("老师：").strip()
        first = ""
        if text in ("q", "quit", "exit"):
            break
        if text:
            agent.run(text)


if __name__ == "__main__":
    main()
