"""Desktop entry point: a real app window (Edge WebView2 on Windows) instead of a browser tab.

The local server (same code as the browser version) runs in a background thread; the window shows the UI.
Native features (file/folder pickers) are exposed to the UI through js_api.
If WebView2 is missing, it falls back to the default browser so the app still works.
"""
from __future__ import annotations

import logging
import os
import shutil
import sys
import threading
import time
import urllib.request
import webbrowser
from pathlib import Path

from .config import Settings, data_dir

HOST = "127.0.0.1"
log = logging.getLogger("lesson_agent")


def setup_logging() -> Path:
    path = data_dir() / "app.log"
    logging.basicConfig(filename=str(path), level=logging.INFO, encoding="utf-8",
                        format="%(asctime)s %(levelname)s %(message)s")
    return path


def wait_ready(url: str, timeout: float = 20) -> bool:
    end = time.time() + timeout
    while time.time() < end:
        try:
            with urllib.request.urlopen(url + "/api/state", timeout=1) as r:
                if r.status == 200:
                    return True
        except Exception:  # noqa: BLE001
            time.sleep(0.2)
    return False


def start_server() -> str:
    import uvicorn

    from .main import free_port
    from .server import app

    port = free_port(8765)
    server = uvicorn.Server(uvicorn.Config(app, host=HOST, port=port, log_level="warning", log_config=None))
    threading.Thread(target=server.run, daemon=True).start()
    url = f"http://{HOST}:{port}"
    if not wait_ready(url):
        raise RuntimeError("local server failed to start")
    return url


def _dialog(kind: str):
    import webview
    fd = getattr(webview, "FileDialog", None)
    if fd is not None:
        return {"open": fd.OPEN, "folder": fd.FOLDER}[kind]
    return {"open": webview.OPEN_DIALOG, "folder": webview.FOLDER_DIALOG}[kind]


class NativeApi:
    """Called from the UI as window.pywebview.api.xxx()."""

    def __init__(self):
        self.window = None

    def is_desktop(self) -> bool:
        return True

    def pick_files(self) -> list[str]:
        """Native file picker; selected files are copied into the workspace uploads folder."""
        paths = self.window.create_file_dialog(
            _dialog("open"), allow_multiple=True,
            file_types=("Lesson materials (*.txt;*.md;*.docx;*.pdf;*.pptx;*.png;*.jpg;*.jpeg)", "All files (*.*)"))
        if not paths:
            return []
        up = Settings.load().ws() / "uploads"
        saved = []
        for p in paths:
            src = Path(p)
            target, k = up / src.name, 1
            while target.exists():
                target, k = up / f"{src.stem}({k}){src.suffix}", k + 1
            shutil.copy2(src, target)
            saved.append(target.name)
        log.info("picked files: %s", saved)
        return saved

    def pick_zip(self) -> str:
        res = self.window.create_file_dialog(_dialog("open"), allow_multiple=False, file_types=("Zip (*.zip)", "All files (*.*)"))
        return str(res[0]) if res else ""

    def pick_folder(self) -> str:
        res = self.window.create_file_dialog(_dialog("folder"))
        return str(res[0]) if res else ""


def smoke() -> int:
    """Packaging self-check for CI: the server starts and the desktop components load.

    Progress is appended to smoke.log after each stage, so a hang shows where it stopped.
    """
    out = Path("smoke.log")

    def step(msg: str) -> None:
        with out.open("a", encoding="utf-8") as f:
            f.write(msg + "\n")

    out.write_text("", encoding="utf-8")
    try:
        step("start")
        url = start_server()
        step(f"server ok {url}")
        import webview  # noqa: F401
        step("webview imported")
        if sys.platform.startswith("win"):
            import clr  # noqa: F401
            step("pythonnet (clr) loaded")
            from webview.platforms import edgechromium  # noqa: F401  loads the WebView2 assemblies
            step("edgechromium loaded")
        step("OK")
        return 0
    except BaseException as e:  # noqa: BLE001
        step(f"FAIL {type(e).__name__}: {e}")
        return 1


def main() -> None:
    if "--run-task" in sys.argv:  # started by Windows Task Scheduler: no window
        setup_logging()
        from .runner import run_task
        i = sys.argv.index("--run-task")
        task_id = sys.argv[i + 1] if i + 1 < len(sys.argv) else "nightly"
        try:
            log.info("scheduled run %s: %s", task_id, run_task(task_id))
        finally:
            os._exit(0)
    if "--smoke" in sys.argv:
        code = smoke()
        os._exit(code)  # hard exit: pythonnet can hang interpreter shutdown
    logpath = setup_logging()
    url = start_server()
    log.info("server at %s", url)
    try:
        import webview

        api = NativeApi()
        api.window = webview.create_window("备课助手 · Lesson Deck Agent", url, js_api=api, width=1320, height=860, min_size=(960, 640),
                                           text_select=True)
        webview.start(private_mode=False, storage_path=str(data_dir() / "webview"))
        log.info("window closed")
        os._exit(0)  # window closed: quit, including the server thread
    except Exception:  # noqa: BLE001 - e.g. no WebView2: fall back to the browser
        log.exception("desktop window failed, falling back to browser")
        webbrowser.open(url)
        print(f"Opened in the browser: {url} (log: {logpath})")
        while True:
            time.sleep(3600)


if __name__ == "__main__":
    main()
