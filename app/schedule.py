"""Windows Task Scheduler integration: register / remove / query the app's scheduled tasks.

Tasks are created from an XML definition so that missed runs (computer off or asleep) start as soon as possible,
and run only while the teacher is logged on (no password needed).
"""
from __future__ import annotations

import csv
import io
import subprocess
import sys
import tempfile
from pathlib import Path
from xml.sax.saxutils import escape

FOLDER = "LessonDeckAgent"
DAYS = ["MON", "TUE", "WED", "THU", "FRI", "SAT", "SUN"]
DAY_XML = {"MON": "Monday", "TUE": "Tuesday", "WED": "Wednesday", "THU": "Thursday", "FRI": "Friday",
           "SAT": "Saturday", "SUN": "Sunday"}


def supported() -> bool:
    return sys.platform.startswith("win")


def task_name(task_id: str) -> str:
    return f"\\{FOLDER}\\{task_id}"


def command_for(task_id: str) -> tuple[str, str, str]:
    """(program, arguments, working directory) that starts a headless run."""
    if getattr(sys, "frozen", False):
        exe = Path(sys.executable)
        return str(exe), f"--run-task {task_id}", str(exe.parent)
    root = Path(__file__).resolve().parent.parent
    return sys.executable, f"-m app.desktop --run-task {task_id}", str(root)


def build_xml(sched: dict, start_date: str = "2026-01-01") -> str:
    hh, mm = (sched.get("time") or "21:30").split(":")[:2]
    days = sched.get("days") or "daily"
    if days == "daily":
        trigger = "<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>"
    else:
        picked = [d for d in days.split(",") if d in DAY_XML] or ["SUN"]
        trigger = ("<ScheduleByWeek><WeeksInterval>1</WeeksInterval><DaysOfWeek>"
                   + "".join(f"<{DAY_XML[d]} />" for d in picked) + "</DaysOfWeek></ScheduleByWeek>")
    prog, args, cwd = command_for(sched["id"])
    return f"""<?xml version="1.0" encoding="UTF-16"?>
<Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
  <RegistrationInfo><Description>Lesson Deck Agent scheduled lesson preparation ({escape(sched['id'])})</Description></RegistrationInfo>
  <Triggers>
    <CalendarTrigger>
      <StartBoundary>{start_date}T{int(hh):02d}:{int(mm):02d}:00</StartBoundary>
      <Enabled>true</Enabled>
      {trigger}
    </CalendarTrigger>
  </Triggers>
  <Principals><Principal id="Author"><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>true</RunOnlyIfNetworkAvailable>
    <ExecutionTimeLimit>PT3H</ExecutionTimeLimit>
    <Enabled>true</Enabled>
  </Settings>
  <Actions Context="Author">
    <Exec><Command>{escape(prog)}</Command><Arguments>{escape(args)}</Arguments><WorkingDirectory>{escape(cwd)}</WorkingDirectory></Exec>
  </Actions>
</Task>
"""


def _run(args: list[str]) -> subprocess.CompletedProcess:
    return subprocess.run(["schtasks", *args], capture_output=True, text=True, timeout=30,
                          creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))


def register(sched: dict) -> dict:
    if not supported():
        return {"ok": False, "error": "Windows only"}
    if not sched.get("enabled"):
        return remove(sched["id"])
    with tempfile.NamedTemporaryFile("w", suffix=".xml", delete=False, encoding="utf-16") as f:
        f.write(build_xml(sched))
        path = f.name
    try:
        r = _run(["/Create", "/F", "/TN", task_name(sched["id"]), "/XML", path])
    finally:
        Path(path).unlink(missing_ok=True)
    return {"ok": r.returncode == 0, "error": (r.stderr or r.stdout).strip() if r.returncode else ""}


def remove(task_id: str) -> dict:
    if not supported():
        return {"ok": True}
    r = _run(["/Delete", "/F", "/TN", task_name(task_id)])
    missing = r.returncode != 0 and ("cannot find" in (r.stderr or "").lower() or "找不到" in (r.stderr or ""))
    return {"ok": r.returncode == 0 or missing}


def query(task_id: str) -> dict:
    """Next run time and whether the task exists. Column positions are used because headers are localised."""
    if not supported():
        return {"exists": False}
    r = _run(["/Query", "/TN", task_name(task_id), "/FO", "CSV", "/V"])
    if r.returncode != 0:
        return {"exists": False}
    rows = list(csv.reader(io.StringIO(r.stdout)))
    if len(rows) < 2:
        return {"exists": True}
    row = rows[1]
    return {"exists": True, "next_run": row[2] if len(row) > 2 else "", "status": row[3] if len(row) > 3 else ""}
