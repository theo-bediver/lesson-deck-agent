"""Browser entry point (development): start the local server and open the default browser."""
from __future__ import annotations

import socket
import threading
import time
import urllib.request
import webbrowser

HOST = "127.0.0.1"
PORT = 8765


def already_running(port: int) -> bool:
    try:
        with urllib.request.urlopen(f"http://{HOST}:{port}/api/state", timeout=1) as r:
            return r.status == 200
    except Exception:  # noqa: BLE001
        return False


def free_port(start: int) -> int:
    for p in range(start, start + 20):
        with socket.socket() as s:
            if s.connect_ex((HOST, p)) != 0:
                return p
    return start


def main() -> None:
    if already_running(PORT):
        webbrowser.open(f"http://{HOST}:{PORT}")
        return
    port = free_port(PORT)
    import uvicorn

    from app.server import app

    threading.Thread(target=lambda: (time.sleep(1.2), webbrowser.open(f"http://{HOST}:{port}")), daemon=True).start()
    print(f"Lesson Deck Agent running at http://{HOST}:{port} (close this window to quit)")
    uvicorn.run(app, host=HOST, port=port, log_level="warning")


if __name__ == "__main__":
    main()
