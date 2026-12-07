"""Settings and paths. All user data stays on this computer."""
from __future__ import annotations

import json
import os
from dataclasses import asdict, dataclass, field
from pathlib import Path

APP_NAME = "LessonDeckAgent"

# Model providers. All use the OpenAI-compatible API, so switching only changes base_url and model.
PRESETS: dict[str, dict[str, str]] = {
    "deepseek": {"label": "DeepSeek", "base_url": "https://api.deepseek.com", "model": "deepseek-v4-pro",
                 "hint": "deepseek-v4-pro (best) / deepseek-flash (cheaper)"},
    "qwen": {"label": "Qwen / 通义千问 (Alibaba Cloud Model Studio)",
             "base_url": "https://dashscope.aliyuncs.com/compatible-mode/v1", "model": "qwen-plus", "hint": ""},
    "custom": {"label": "Custom (any OpenAI-compatible API)", "base_url": "", "model": "", "hint": ""},
}


def data_dir() -> Path:
    """Settings, memory, sessions and logs. On Windows: %APPDATA%\\LessonDeckAgent."""
    base = os.environ.get("LESSON_AGENT_HOME") or os.environ.get("APPDATA") or str(Path.home() / ".config")
    p = Path(base) / APP_NAME
    p.mkdir(parents=True, exist_ok=True)
    return p


def default_workspace() -> Path:
    """A folder teachers can find easily: Documents\\LessonDeckAgent."""
    docs = Path.home() / "Documents"
    return (docs if docs.exists() else Path.home()) / "LessonDeckAgent"


@dataclass
class Settings:
    provider: str = "deepseek"
    base_url: str = PRESETS["deepseek"]["base_url"]
    model: str = PRESETS["deepseek"]["model"]
    api_key: str = ""
    workspace: str = field(default_factory=lambda: str(default_workspace()))
    temperature: float = 0.4
    language: str = "auto"  # UI language: auto / zh / en
    run_budget_tokens: int = 2_000_000  # stop an unattended run after this many tokens
    schedules: list = field(default_factory=lambda: [
        {"id": "nightly", "kind": "inbox", "enabled": False, "time": "21:30", "days": "daily"},
        {"id": "weekly", "kind": "plan", "enabled": False, "time": "20:00", "days": "SUN"},
    ])
    engine: str = "fast"  # fast = built-in renderer; or the name of an installed design skill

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
        s.api_key = os.environ.get("LESSON_AGENT_API_KEY", s.api_key)  # env var wins, handy for development
        return s

    def save(self) -> None:
        self.path().write_text(json.dumps(asdict(self), ensure_ascii=False, indent=2), encoding="utf-8")

    def ui_lang(self) -> str:
        return self.language if self.language in ("zh", "en") else "zh"

    def public(self) -> dict:
        d = asdict(self)
        d["api_key"] = ("…" + self.api_key[-4:]) if self.api_key else ""
        d["has_key"] = bool(self.api_key)
        return d

    def ws(self) -> Path:
        """Root of the fixed lesson folder (created with its standard sub-folders)."""
        return self.layout().root

    def layout(self):
        from .workspace import Layout
        p = Path(self.workspace).expanduser()
        if not p.is_absolute():
            p = default_workspace()
        return Layout.ensure(p, self.ui_lang())
