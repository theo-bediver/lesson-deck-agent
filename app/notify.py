"""Best-effort desktop notifications. Never raises."""
from __future__ import annotations

import logging
import subprocess
import sys

log = logging.getLogger("lesson_agent")

_PS = r"""
[Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] > $null
$t = [Windows.UI.Notifications.ToastNotificationManager]::GetTemplateContent([Windows.UI.Notifications.ToastTemplateType]::ToastText02)
$x = $t.GetElementsByTagName('text')
$x.Item(0).AppendChild($t.CreateTextNode($env:LDA_TITLE)) > $null
$x.Item(1).AppendChild($t.CreateTextNode($env:LDA_BODY)) > $null
$n = [Windows.UI.Notifications.ToastNotification]::new($t)
$id = '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe'
[Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($id).Show($n)
"""


def toast(title: str, body: str) -> None:
    if not sys.platform.startswith("win"):
        log.info("notify: %s — %s", title, body)
        return
    try:
        import os
        env = dict(os.environ, LDA_TITLE=title, LDA_BODY=body)  # pass text via env: no quoting issues
        subprocess.run(["powershell", "-NoProfile", "-NonInteractive", "-Command", _PS], env=env, timeout=20,
                       creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0), capture_output=True)
    except Exception:  # noqa: BLE001
        log.exception("toast failed")
