@echo off
REM 在 Windows 上本地打包：双击运行，生成 dist\备课助手.exe
python -m pip install -r requirements.txt pyinstaller -i https://pypi.tuna.tsinghua.edu.cn/simple
pyinstaller --noconfirm --onefile --name "备课助手" ^
  --add-data "app/web;app/web" ^
  --collect-data pptx --collect-data docx ^
  --collect-submodules uvicorn ^
  packaging/launcher.py
pause
