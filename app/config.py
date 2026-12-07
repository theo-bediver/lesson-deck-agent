"""设置与路径。所有用户数据都保存在本机。"""
from __future__ import annotations

import json
import os
from dataclasses import asdict, dataclass, field
from pathlib import Path

APP_NAME = "LessonDeckAgent"

# 预设的模型服务商。都走 OpenAI 兼容接口，换服务商只需改 base_url 和 model。
PRESETS: dict[str, dict[str, str]] = {
    "deepseek": {"label": "DeepSeek（推荐 deepseek-v4-pro；更便宜可填 deepseek-flash）", "base_url": "https://api.deepseek.com", "model": "deepseek-v4-pro"},
    "qwen": {"label": "通义千问（阿里云百炼）", "base_url": "https://dashscope.aliyuncs.com/compatible-mode/v1", "model": "qwen-plus"},
    "custom": {"label": "自定义（任何 OpenAI 兼容接口）", "base_url": "", "model": ""},
}


def data_dir() -> Path:
    """设置、记忆、会话的存放位置：Windows 上是 %APPDATA%\\LessonDeckAgent。"""
    base = os.environ.get("LESSON_AGENT_HOME") or os.environ.get("APPDATA") or str(Path.home() / ".config")
    p = Path(base) / APP_NAME
    p.mkdir(parents=True, exist_ok=True)
    return p


def default_workspace() -> Path:
    """老师能直接找到的文件夹：文档\\备课助手。"""
    docs = Path.home() / "Documents"
    return (docs if docs.exists() else Path.home()) / "备课助手"


@dataclass
class Settings:
    provider: str = "deepseek"
    base_url: str = PRESETS["deepseek"]["base_url"]
    model: str = PRESETS["deepseek"]["model"]
    api_key: str = ""
    workspace: str = field(default_factory=lambda: str(default_workspace()))
    temperature: float = 0.4

    @classmethod
    def path(cls) -> Path:
        return data_dir() / "settings.json"

    @classmethod
    def load(cls) -> "Settings":
        s = cls()
        if cls.path().exists():
            try:
                raw = json.loads(cls.path().read_text(encoding="utf-8"))
                for k, v in raw.items():
                    if hasattr(s, k):
                        setattr(s, k, v)
            except (OSError, json.JSONDecodeError):
                pass
        # 环境变量优先，方便开发调试
        s.api_key = os.environ.get("LESSON_AGENT_API_KEY", s.api_key)
        return s

    def save(self) -> None:
        self.path().write_text(json.dumps(asdict(self), ensure_ascii=False, indent=2), encoding="utf-8")

    def public(self) -> dict:
        d = asdict(self)
        d["api_key"] = ("已设置（尾号 " + self.api_key[-4:] + "）") if self.api_key else ""
        d["has_key"] = bool(self.api_key)
        return d

    def ws(self) -> Path:
        p = Path(self.workspace)
        for sub in ("uploads", "output"):
            (p / sub).mkdir(parents=True, exist_ok=True)
        return p
