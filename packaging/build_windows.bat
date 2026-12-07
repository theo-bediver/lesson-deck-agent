@echo off
REM 在 Windows 上本地打包桌面版：双击运行，生成 dist\LessonDeckAgent.exe
python -m pip install -r requirements.txt pyinstaller -i https://pypi.tuna.tsinghua.edu.cn/simple
pyinstaller --noconfirm --onefile --windowed --name LessonDeckAgent ^
  --add-data "app/web;app/web" ^
  --collect-data pptx --collect-data docx ^
  --collect-submodules uvicorn ^
  --collect-all webview --collect-all clr_loader --hidden-import clr ^
  packaging/launcher.py
pause
