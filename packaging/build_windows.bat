@echo off
REM Build the desktop app on Windows: double-click to produce dist\LessonDeckAgent.exe
REM Uses the Tsinghua PyPI mirror, which is fast from mainland China.
python -m pip install -r requirements.txt pyinstaller -i https://pypi.tuna.tsinghua.edu.cn/simple
pyinstaller --noconfirm --onefile --windowed --name LessonDeckAgent ^
  --add-data "app/web;app/web" ^
  --collect-data pptx --collect-data docx ^
  --collect-submodules uvicorn ^
  --collect-all webview --collect-all clr_loader --hidden-import clr ^
  --paths . ^
  packaging/launcher.py
pause
