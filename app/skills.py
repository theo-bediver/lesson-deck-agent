"""Skills: SKILL.md-style workflows (e.g. PPT Master) that the agent can load and follow.

A skill lives in <data_dir>/skills/<name>/ with a SKILL.md (YAML front matter: name, description).
Skills that ship Python scripts get their own virtual environment in <data_dir>/envs/<name>/, created with a
Python 3.10+ found on the computer, so the frozen app never has to bundle their (large) dependencies.

The agent gets narrow tools for skills: read files in the skill and the lesson folder, write files only in the
lesson folder's projects/ area, and run only scripts that belong to the active skill.
"""
from __future__ import annotations

import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import urllib.request
import zipfile
from pathlib import Path

from .config import data_dir

PIP_INDEX = "https://pypi.tuna.tsinghua.edu.cn/simple"  # fast from mainland China; pip falls back to nothing else

KNOWN = {
    "ppt-master": {
        "label": "PPT Master",
        "repo": "https://github.com/hugohe3/ppt-master",
        "subdir": "skills/ppt-master",
        "urls": ["https://codeload.github.com/hugohe3/ppt-master/zip/refs/heads/main"],
        "license": "MIT, Copyright (c) 2025-2026 Hugo He",
    }
}

_jobs: dict[str, dict] = {}  # install progress, keyed by skill name


def skills_root() -> Path:
    p = data_dir() / "skills"
    p.mkdir(parents=True, exist_ok=True)
    return p


def envs_root() -> Path:
    p = data_dir() / "envs"
    p.mkdir(parents=True, exist_ok=True)
    return p


def _front_matter(text: str) -> dict:
    m = re.match(r"---\s*\n(.*?)\n---", text, re.S)
    out: dict = {}
    if not m:
        return out
    block = m.group(1)
    for key in ("name", "description"):
        mm = re.search(rf"^{key}:\s*(>-?|\|)?\s*(.*?)(?=^\w[\w-]*:|\Z)", block, re.S | re.M)
        if mm:
            out[key] = " ".join(mm.group(2).split())
    return out


def skill_dir(name: str) -> Path:
    return skills_root() / name


def venv_python(name: str) -> Path:
    env = envs_root() / name
    return env / ("Scripts/python.exe" if sys.platform.startswith("win") else "bin/python")


def status(name: str) -> dict:
    d = skill_dir(name)
    st = {"name": name, "installed": (d / "SKILL.md").exists(), "env": venv_python(name).exists(),
          "needs_env": (d / "requirements.txt").exists(), "job": _jobs.get(name)}
    meta_file = d / ".lda.json"
    if meta_file.exists():
        st.update(json.loads(meta_file.read_text(encoding="utf-8")))
    st["ready"] = st["installed"] and (not st["needs_env"] or st.get("env_ok", False))
    return st


def list_installed() -> list[dict]:
    rows = []
    for d in sorted(skills_root().iterdir()):
        md = d / "SKILL.md"
        if d.is_dir() and md.exists():
            fm = _front_matter(md.read_text(encoding="utf-8", errors="ignore"))
            rows.append({"name": d.name, "description": fm.get("description", "")[:300], **status(d.name)})
    return rows


# ---------------- installing ----------------
def find_python() -> list[str] | None:
    """A Python 3.10+ interpreter on this computer (the app itself may be frozen)."""
    cands = [["py", "-3.12"], ["py", "-3.11"], ["py", "-3.10"], ["py", "-3"], ["python"], ["python3"]]
    if not getattr(sys, "frozen", False):
        cands.insert(0, [sys.executable])
    for c in cands:
        try:
            r = subprocess.run(c + ["-c", "import sys;print(sys.version_info[0]*100+sys.version_info[1])"],
                               capture_output=True, text=True, timeout=20,
                               creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            if r.returncode == 0 and int(r.stdout.strip() or 0) >= 310:
                return c
        except (OSError, ValueError, subprocess.TimeoutExpired):
            continue
    return None


def _log(name: str, line: str) -> None:
    job = _jobs.setdefault(name, {"state": "running", "log": []})
    job["log"] = (job["log"] + [line.rstrip()])[-40:]


def extract_skill(zip_path: Path, name: str) -> Path:
    """Copy only the skill sub-folder out of a repository zip (or a zip of the skill itself)."""
    sub = KNOWN.get(name, {}).get("subdir", "")
    target = skill_dir(name)
    with zipfile.ZipFile(zip_path) as z:
        names = z.namelist()
        prefix = None
        for n in names:  # find ".../<subdir>/SKILL.md" or "<name>/SKILL.md" or "SKILL.md"
            if n.endswith("SKILL.md") and (not sub or n.rstrip("/").endswith(sub + "/SKILL.md") or n.count("/") <= 1):
                prefix = n[: -len("SKILL.md")]
                break
        if prefix is None:
            raise ValueError("SKILL.md not found in the zip")
        tmp = Path(tempfile.mkdtemp(prefix="skill-"))
        for n in names:
            if n.startswith(prefix) and not n.endswith("/"):
                rel = n[len(prefix):]
                if ".." in Path(rel).parts:
                    continue
                dest = tmp / rel
                dest.parent.mkdir(parents=True, exist_ok=True)
                with z.open(n) as src, open(dest, "wb") as out:
                    shutil.copyfileobj(src, out)
    if target.exists():
        shutil.rmtree(target)
    shutil.move(str(tmp), str(target))
    return target


def extract_from_folder(folder: Path, name: str) -> Path:
    target = skill_dir(name)
    if target.exists():
        shutil.rmtree(target)
    shutil.copytree(folder, target, ignore=shutil.ignore_patterns("__pycache__", "*.pyc"))
    return target


def download(url: str, name: str) -> Path:
    tmp = Path(tempfile.mkdtemp()) / "skill.zip"
    req = urllib.request.Request(url, headers={"User-Agent": "LessonDeckAgent"})
    with urllib.request.urlopen(req, timeout=60) as r, open(tmp, "wb") as f:
        total, got, last = int(r.headers.get("Content-Length") or 0), 0, 0
        while chunk := r.read(1 << 16):
            f.write(chunk)
            got += len(chunk)
            if got - last > 5 << 20:
                last = got
                _log(name, f"downloaded {got >> 20} MB" + (f" / {total >> 20} MB" if total else ""))
    return tmp


def setup_env(name: str, index_url: str = PIP_INDEX) -> bool:
    req = skill_dir(name) / "requirements.txt"
    if not req.exists():
        return True
    py = find_python()
    if not py:
        _log(name, "NO_PYTHON")
        return False
    env = envs_root() / name
    if not venv_python(name).exists():
        _log(name, "creating environment…")
        subprocess.run(py + ["-m", "venv", str(env)], check=True, capture_output=True,
                       creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    _log(name, "installing packages (this can take several minutes)…")
    proc = subprocess.Popen([str(venv_python(name)), "-m", "pip", "install", "--disable-pip-version-check",
                             "-i", index_url, "-r", str(req)], stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                            text=True, encoding="utf-8", errors="replace",
                            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    for line in proc.stdout:  # type: ignore[union-attr]
        if line.startswith(("Collecting", "Successfully", "ERROR")):
            _log(name, line)
    ok = proc.wait() == 0
    (skill_dir(name) / ".lda.json").write_text(json.dumps({"env_ok": ok, "python": " ".join(py)}), encoding="utf-8")
    return ok


def install(name: str, source: str = "", index_url: str = PIP_INDEX) -> None:
    """Install a skill in a background thread. source: local zip, local folder, URL, or '' for the default URLs."""
    def work():
        _jobs[name] = {"state": "running", "log": []}
        try:
            src = Path(source) if source and not source.startswith("http") else None
            if src and src.is_dir():
                extract_from_folder(src, name)
            elif src and src.is_file():
                extract_skill(src, name)
            else:
                urls = [source] if source else KNOWN.get(name, {}).get("urls", [])
                last_err = None
                for u in urls:
                    try:
                        _log(name, f"downloading {u}")
                        extract_skill(download(u, name), name)
                        last_err = None
                        break
                    except Exception as e:  # noqa: BLE001
                        last_err = e
                        _log(name, f"failed: {e}")
                if last_err:
                    raise last_err
            _log(name, "skill files installed")
            ok = setup_env(name, index_url)
            _jobs[name]["state"] = "done" if ok else "error"
        except Exception as e:  # noqa: BLE001
            _log(name, f"ERROR {type(e).__name__}: {e}")
            _jobs[name]["state"] = "error"

    threading.Thread(target=work, daemon=True).start()


# ---------------- running ----------------
def run_script(name: str, script: str, args: list[str], cwd: Path, timeout: int = 300) -> dict:
    d = skill_dir(name).resolve()
    p = (d / script).resolve() if not Path(script).is_absolute() else Path(script).resolve()
    if not str(p).startswith(str(d)) or p.suffix != ".py" or not p.exists():
        return {"error": f"Only existing .py scripts inside the skill can be run: {script}"}
    py = venv_python(name)
    exe = [str(py)] if py.exists() else (find_python() or [sys.executable])
    cwd.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ, PYTHONIOENCODING="utf-8", PYTHONUTF8="1")
    try:
        r = subprocess.run(exe + [str(p), *[str(a) for a in args]], cwd=str(cwd), capture_output=True, text=True,
                           encoding="utf-8", errors="replace", timeout=min(max(30, timeout), 900), env=env,
                           creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    except subprocess.TimeoutExpired:
        return {"error": f"Timed out after {timeout}s"}
    tail = lambda s: s[-4000:] if len(s) > 4000 else s  # noqa: E731
    return {"exit_code": r.returncode, "stdout": tail(r.stdout), "stderr": tail(r.stderr)}
