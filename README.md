# 备课助手 Agent（lesson-deck-agent）

给中小学老师用的备课 Agent：用国内能直接访问的大模型 API（默认 DeepSeek），按老师的课程要求和自己的 PPT 模板，
生成**带讲课备注的 PPT** 和**一页纸讲课流程卡**，并且会**记住老师的习惯**，越用越顺手。

它是一个 Windows 桌面软件：双击打开独立窗口（用系统自带的 Edge WebView2），像聊天一样使用；可以用系统的文件选择框从电脑任何位置选资料。程序和文件都在老师自己的电脑上，只有对话内容会发给模型服务商。

## 为什么要做专用 Agent

通用模型直接“写一份 PPT”，弱一些的模型常见问题是：排版溢出、内容拼凑、没有讲课主线、过一阵就忘了老师的偏好。
这个项目的思路是**把难的部分从模型手里拿出来**：

| 环节 | 谁负责 | 为什么 |
|---|---|---|
| 理解课程要求、组织内容、写讲解和过渡语 | 模型 | 这是语言模型擅长的 |
| 版式、字号、对齐、不溢出 | 程序（`render_pptx.py`） | 用代码计算字号，排不下就报错让模型拆页 |
| 字数、条数、题目格式 | 程序校验（`spec.py`） | 不合格的内容带着具体错误退回给模型自己改 |
| 工作流程（先大纲 → 老师确认 → 分批写 → 生成 → 自检） | 系统提示 + 工具设计 | 把大任务拆小，每一步都在弱模型的能力范围内 |
| 记住老师 | 记忆模块（`memory.py`） | 每轮结束自动提取稳定偏好，下次注入提示词；老师可查看和删除 |

## 架构

```
浏览器界面 (app/web/index.html)
     │  SSE 实时显示每一步
FastAPI 本地服务 (app/server.py, 仅 127.0.0.1)
     │
Agent 循环 (app/agent.py)  ── 模型 ⇄ 工具，直到给出最终答复（思路同 Claude Code）
     │            │
  LLM 接口      工具 (app/tools/)
 (OpenAI 兼容)   ├─ list_files / read_document   读课程要求、教材（txt/md/docx/pdf/pptx）
                 ├─ inspect_template              分析老师的模板（版式、配色、字体）
                 ├─ set_outline / write_slides    大纲 → 分批写内容（带校验）
                 ├─ view_deck / delete_slides
                 ├─ render_deck                   生成 PPT + 流程卡 + 自动检查
                 └─ remember / forget             记忆
```

页面类型：封面、章节、要点、左右对比、课堂提问、流程步骤、小测验、小结。每页（封面除外）都带讲课字段：
时间、要讲清楚的一句话、学生活动、过渡语，自动写进 PPT 备注和流程卡。

## 给老师用（Windows）

1. 下载 `LessonDeckAgent.exe`（GitHub Actions 自动打包，见下文），双击运行，会打开“备课助手”窗口。
   （极少数电脑缺少 WebView2 时会自动改用浏览器打开。）
2. 只有第一次会弹出“设置”：填 DeepSeek 的 API Key（在 platform.deepseek.com 的 API Keys 页面创建），点“测试连接”。以后一直用这个设置，不会再提醒，除非你自己去改。
3. 在输入框里说要做什么课，把课程要求、教材、自己的模板 PPT 拖进去。助手会先给大纲，确认后生成文件。
4. 生成的文件在“文档\备课助手\output”里；点“🧠 我的习惯”可以查看和管理记忆。

> 模型：默认 `deepseek-v4-pro`，想更便宜可以在设置里改成 `deepseek-flash`；也可以换成通义千问或任何 OpenAI 兼容接口。

## 开发

```bash
pip install -r requirements.txt pytest
python -m pytest -q                         # 用假模型跑完整流程，不需要联网
LESSON_AGENT_FAKE=1 python -m app.main      # 用假模型演示界面
LESSON_AGENT_API_KEY=sk-xxx python -m app.cli "七年级生物《病毒》，20 分钟"   # 命令行接真模型调试
python -m app.desktop                       # 桌面窗口版（Windows / macOS）
python -m app.main                          # 浏览器版（开发调试用）
```

打包：推送 `v*` 标签或手动运行 Actions 里的 “Build Windows exe”，产物是 `LessonDeckAgent.exe`；
也可以在 Windows 上双击 `packaging/build_windows.bat` 本地打包（用清华 pip 镜像）。

## 路线图

- [x] v0.1：PPT（套用老师模板）+ 讲课备注 + 流程卡 + 记忆 + 本地界面
- [x] v0.2：桌面软件窗口、系统文件/文件夹选择框；API 设置只在第一次提醒
- [ ] v0.3：互动组件库（拖拽分类、流程模拟、小测验）→ 离线 HTML，PPT 里按钮直接打开
- [ ] v0.4：3D 结构查看组件；“参考页克隆”（直接复用模板里老师自己设计的版式页）
- [ ] 用真实老师的反馈做评测集，比较不同模型的效果

## 隐私

API Key、记忆、会话、运行日志（app.log）都存在本机 `%APPDATA%\LessonDeckAgent`；上传的资料和生成的课件在“备课文件夹”。
本地服务只监听 127.0.0.1。
