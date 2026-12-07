"""Skills: install from a folder or zip, load SKILL.md, run only the skill's own scripts, write only under projects/."""
from __future__ import annotations

import zipfile

import pytest

from app import skills
from app.memory import Memory
from app.session import Session
from app.tools import Ctx, dispatch

SKILL_MD = """---
name: demo-skill
description: >
  A tiny test skill.
---
# Demo
Run `${SKILL_DIR}/scripts/hello.py`.
"""


@pytest.fixture()
def demo(tmp_path, monkeypatch):
    monkeypatch.setenv("LESSON_AGENT_HOME", str(tmp_path / "home"))
    src = tmp_path / "repo" / "skills" / "demo-skill"
    (src / "scripts").mkdir(parents=True)
    (src / "SKILL.md").write_text(SKILL_MD, encoding="utf-8")
    (src / "scripts" / "hello.py").write_text(
        "import sys, pathlib\npathlib.Path('made.txt').write_text('hi')\nprint('hello', *sys.argv[1:])\n", encoding="utf-8")
    ws = tmp_path / "ws"
    ws.mkdir()
    ctx = Ctx(workspace=ws, session=Session(tmp_path / "s"), memory=Memory(tmp_path / "m.json"), engine="demo-skill")
    return src, ws, ctx


def test_install_from_folder_and_run(demo):
    src, ws, ctx = demo
    skills.extract_from_folder(src, "demo-skill")
    assert skills.status("demo-skill")["ready"]  # no requirements.txt → no environment needed
    r = dispatch("use_skill", {"name": "demo-skill"}, ctx)
    assert skills.skill_dir("demo-skill").as_posix() in r["skill_md"]
    r = dispatch("run_skill_script", {"script": "scripts/hello.py", "args": ["world"]}, ctx)
    assert r["exit_code"] == 0 and "hello world" in r["stdout"]
    assert (ws / "projects" / "made.txt").exists()  # scripts run inside projects/


def test_install_from_repo_zip(demo, tmp_path):
    src, ws, ctx = demo
    z = tmp_path / "repo.zip"
    with zipfile.ZipFile(z, "w") as f:
        for p in (tmp_path / "repo").rglob("*"):
            if p.is_file():
                f.write(p, "ppt-main/" + p.relative_to(tmp_path / "repo").as_posix())
    skills.extract_skill(z, "demo-skill")
    assert (skills.skill_dir("demo-skill") / "scripts" / "hello.py").exists()


def test_sandbox(demo):
    src, ws, ctx = demo
    skills.extract_from_folder(src, "demo-skill")
    dispatch("use_skill", {"name": "demo-skill"}, ctx)
    assert "error" in dispatch("write_file", {"path": "../outside.txt", "content": "x"}, ctx)
    assert "error" in dispatch("run_skill_script", {"script": "../../../etc/hosts"}, ctx)
    assert "error" in dispatch("read_file", {"path": "/etc/hosts"}, ctx)
    assert dispatch("write_file", {"path": "p1/spec.md", "content": "ok"}, ctx)["ok"]


def test_skill_tools_hidden_without_engine(demo):
    from app.tools import schemas_for
    src, ws, ctx = demo
    ctx.engine, ctx.mode = "", "generate"
    names = {s["function"]["name"] for s in schemas_for(ctx)}
    assert "run_skill_script" not in names and "render_deck" in names
