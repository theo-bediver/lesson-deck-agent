"""桌面版入口：独立的软件窗口（Windows 上用系统自带的 Edge WebView2），不再借用浏览器。

结构：后台线程跑本地服务（和网页版同一套代码），前台是原生窗口；
原生能力（选文件、选文件夹、打开文件）通过 js_api 暴露给界面。
如果这台电脑缺少 WebView2，就自动退回到浏览器打开，保证能用。
"""
from __future__ import annotations

import logging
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
        raise RuntimeError("本地服务没有启动成功")
    return url


def _dialog(kind: str):
    import webview
    fd = getattr(webview, "FileDialog", None)
    if fd is not None:
        return {"open": fd.OPEN, "folder": fd.FOLDER}[kind]
    return {"open": webview.OPEN_DIALOG, "folder": webview.FOLDER_DIALOG}[kind]


class NativeApi:
    """界面里通过 window.pywebview.api.xxx() 调用。"""

    def __init__(self):
        self.window = None

    def is_desktop(self) -> bool:
        return True

    def pick_files(self) -> list[str]:
        """系统文件选择框：选中的文件复制进备课文件夹的 uploads。"""
        paths = self.window.create_file_dialog(
            _dialog("open"), allow_multiple=True,
            file_types=("课程资料与模板 (*.txt;*.md;*.docx;*.pdf;*.pptx;*.png;*.jpg;*.jpeg)", "所有文件 (*.*)"))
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

    def pick_folder(self) -> str:
        res = self.window.create_file_dialog(_dialog("folder"))
        return str(res[0]) if res else ""


def smoke() -> int:
    """打包自检（CI 用）：服务能起来、桌面组件能加载。结果写进当前目录的 smoke.log。"""
    out = Path("smoke.log")
    try:
        url = start_server()
        import webview  # noqa: F401
        if sys.platform.startswith("win"):
            from webview.platforms import edgechromium  # noqa: F401  会加载 pythonnet 和 WebView2 组件
        out.write_text(f"OK {url}\n", encoding="utf-8")
        return 0
    except Exception as e:  # noqa: BLE001
        out.write_text(f"FAIL {type(e).__name__}: {e}\n", encoding="utf-8")
        return 1


def main() -> None:
    if "--smoke" in sys.argv:
        sys.exit(smoke())
    logpath = setup_logging()
    url = start_server()
    log.info("server at %s", url)
    try:
        import webview

        api = NativeApi()
        api.window = webview.create_window("备课助手", url, js_api=api, width=1320, height=860, min_size=(960, 640),
                                           text_select=True)
        webview.start(private_mode=False, storage_path=str(data_dir() / "webview"))
    except Exception:  # noqa: BLE001 - 没有 WebView2 等情况，退回浏览器
        log.exception("desktop window failed, falling back to browser")
        webbrowser.open(url)
        print(f"备课助手已在浏览器中打开：{url}（日志：{logpath}）")
        while True:
            time.sleep(3600)


if __name__ == "__main__":
    main()
