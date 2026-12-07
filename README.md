# Lesson Deck Agent · 备课助手

[English](#english) | [中文](#中文)

## English

A desktop agent that helps school teachers build lesson slides. It uses any OpenAI-compatible model API
(DeepSeek by default, which is directly reachable from mainland China), follows the teacher's course requirements
and **their own PPT template**, and produces a **deck with speaker notes** plus a **one-page lesson flow card**.
It **remembers each teacher's habits**, so it gets better the more it is used.

It is a native Windows app written in **C# / .NET 8** (WPF window + Edge WebView2 for the UI), shipped as one
self-contained `LessonDeckAgent.exe`: no Python or .NET install needed. It shows a start-up screen at once and is
ready in a second or two. The interface is in Chinese or English. Files stay on the teacher's computer; only the
conversation is sent to the model provider.

### Why a specialised agent

Asking a general model to "make slides" fails in predictable ways with weaker models: overflowing text,
no storyline, forgotten preferences. This project moves the hard parts out of the model:

| Step | Owner | Why |
|---|---|---|
| Understanding the brief, organising content, writing explanations and transitions | Model | What language models are good at |
| Layout, font size, alignment, no overflow | Code (`DeckRenderer.cs`, raw OpenXML) | Font sizes are computed; anything that cannot fit is reported back so the model splits the slide |
| Word counts, item counts, quiz format | Code validation (`Spec.cs`) | Invalid content goes back to the model with concrete errors to fix |
| Workflow (outline → teacher confirms → write in batches → render → self-check) | System prompt + tool design | Big task split into steps a weaker model can handle |
| Remembering the teacher | Memory (`Memory.cs`) | Durable preferences are extracted after each turn and injected next time; the teacher can view and delete them |

### Architecture

```
LessonDeckAgent.exe (src/LessonDeck.App)  WPF window: start-up screen → Edge WebView2 showing the UI
     │  UI: src/LessonDeck.Core/Web/index.html (zh / en), live progress over server-sent events
Local HTTP server (Server/HttpServer.cs + Api.cs, 127.0.0.1 only, rejects other origins)
     │
Agent loop (Agent.cs)  ── model ⇄ tools until a final answer (same idea as Claude Code)
     │            │
  LlmClient     Tools (Tools/ToolBox.cs)
 (OpenAI-        ├─ list_files / read_document   course requirements, textbook pages (txt/md/docx/pdf/pptx)
  compatible;    ├─ inspect_template              the teacher's template (layouts, colours, fonts)
  keeps DeepSeek ├─ set_outline / write_slides    outline → content in validated batches
  reasoning_     ├─ view_deck / delete_slides
  content)       ├─ render_deck                   PPT + flow card + layout check (Render/, no Office needed)
                 ├─ remember / forget             memory
                 └─ skills, inbox and scheduling tools (Skills/, Lessons/)
```

The core library (`src/LessonDeck.Core`) has no package dependencies except the optional PDF reader (PdfPig), so it builds
and tests on any OS. The desktop shell is the only Windows-specific part.

Slide types: cover, section, bullets, two-column comparison, class question, process steps, quiz, summary.
Every slide except the cover carries teaching fields (minutes, key point, student activity, transition) that go
into the speaker notes and the flow card. Model-facing prompts and tool messages are in English; the agent replies
in the teacher's language, and slide labels follow the lesson language.

### For teachers (Windows)

1. Download `LessonDeckAgent.exe` from the latest successful run under **Actions → Build Windows exe → Artifacts**.
2. Double-click it. A “备课助手 · Lesson Deck Agent” window opens with a start-up screen. Windows 11 has the WebView2
   component built in; on an old Windows 10 without it, the window offers a download link and a browser fallback.
3. On first run only, Settings opens: paste a DeepSeek API key (platform.deepseek.com → API Keys) and test the connection.
   The provider is then used until you change it; you won't be asked again.
4. Describe the lesson, drag in requirements/templates. You get an outline first, then the files in the `Done` folder of `Documents\LessonDeckAgent`.

Model: `deepseek-v4-pro` by default (`deepseek-flash` is cheaper). Qwen or any OpenAI-compatible endpoint also works.

### Scheduled preparation (v0.3)

The lesson folder has a fixed layout: `Inbox`, `Templates`, `Plan`, `Done`, `Review` (Chinese names in the Chinese UI).
Put each lesson's materials in a sub-folder of `Inbox`. At the scheduled time (Windows Task Scheduler, even when the app
is closed) the agent drafts an **outline only**; the teacher confirms it in the app (build now, or build tonight),
then the deck, flow card and a report land in `Done`. Lessons missing essential information go to `Review` with questions.
A weekly task can read the `Plan` folder and create next week's lessons. Every run has a token budget. See
[docs/scheduled-tasks.md](docs/scheduled-tasks.md).

### Design engine: PPT Master (optional)

[PPT Master](https://github.com/hugohe3/ppt-master) (MIT, by Hugo He) can be installed from Settings as the "Design" engine.
It is downloaded at first use (not bundled) together with its own Python environment, which needs Python 3.10+ on the
computer. The agent loads its SKILL.md and works through narrow tools: read files in the skill and the lesson folder,
write only under `projects/`, and run only the skill's own scripts. The built-in "Fast" engine stays the default because
it is reliable with cheaper models; PPT Master's author notes that cheaper models leave more to do.

### Development

```bash
dotnet run --project tests/LessonDeck.Tests            # all tests: agent flow with a fake model, renderer, server, scheduling, skills
dotnet run --project tests/LessonDeck.Tests -- serve   # UI on http://127.0.0.1:8795 with the offline fake model
dotnet publish src/LessonDeck.App -c Release -r win-x64 -o dist   # Windows: one self-contained exe
```

Every push to `main` builds the exe in GitHub Actions, runs the tests, then starts the real exe with `--smoke`: it opens
the window, loads the UI in WebView2 and waits until the page reports ready. It also checks the headless
`--run-task` entry point used by Windows Task Scheduler. The earlier Python version is in the git history (v0.3.0, commit 17f5309).

### Roadmap

- [x] v0.1: template-aware PPT, speaker notes, flow card, memory, local UI
- [x] v0.2: desktop window, native file/folder pickers, settings prompt only on first run, Chinese/English UI
- [x] v0.3: fixed lesson folder, scheduled preparation (outline first, build after the teacher confirms), skills framework, PPT Master design engine
- [x] v0.4: rewritten in C# / .NET 8 (fast native start, one exe), warm new interface, DeepSeek thinking-mode support
- [ ] v0.5: interactive components (drag-to-classify, process simulation, quiz, 3D) as offline HTML linked from the deck; slide preview; visual self-check
- [ ] v0.6: learn from the teacher's edits; after-class feedback; question bank
- [ ] An evaluation set from real teacher feedback to compare models

### Privacy

API key, memory, sessions and the log (`app.log`) are stored in `%APPDATA%\LessonDeckAgent`;
uploads and generated decks are in the lesson folder. The local server only listens on 127.0.0.1.

## 中文

给中小学老师用的备课 Agent 桌面软件。用国内能直接访问的大模型 API（默认 DeepSeek，也可以换成通义千问或任何 OpenAI 兼容接口），
按老师的课程要求和**自己的 PPT 模板**，生成**带讲课备注的 PPT** 和**一页纸讲课流程卡**，并且会**记住老师的习惯**。界面支持中文和英文。

**v0.4**：改用 C# / .NET 8 重写，原生 Windows 程序，单个 exe，双击立即出现启动画面，一两秒可用；界面换成温暖的教育风格；支持 DeepSeek 思考模式下的工具调用。

**v0.3**：固定备课文件夹（待备课 / 模板 / 教学计划 / 已完成 / 待确认）；定时备课（Windows 任务计划，软件关着也能运行）：夜里只拟大纲，老师确认后再生成课件；每周可按教学计划自动建课；可选“精美模式”（PPT Master，首次使用时下载安装，需要本机 Python 3.10+）。

**使用方法（Windows）**
1. 在仓库的 **Actions → Build Windows exe → Artifacts** 里下载最新的 `LessonDeckAgent.exe`。
2. 双击打开“备课助手”窗口。Windows 11 自带 WebView2 组件；老的 Windows 10 如果缺少，窗口里会给出下载链接，也可以先用浏览器打开。
3. 只有第一次会弹出设置：填 DeepSeek 的 API Key，点“测试连接”。之后一直使用这个设置，不再提醒，除非你自己去改。
4. 说要做什么课，把课程要求、模板拖进来。先出大纲，确认后生成文件，保存在“文档\LessonDeckAgent\已完成”。

**设计思路**：把容易出错的部分交给程序。排版和字号由代码计算，保证不溢出；每页的字数、条数由程序校验，不合格就退回给模型修改；
大任务拆成“大纲 → 确认 → 分批写 → 生成 → 自检”的小步骤；每轮结束自动整理老师的稳定偏好，下次直接用上。

隐私：API Key、记忆、会话和日志都保存在本机 `%APPDATA%\LessonDeckAgent`，本地服务只监听 127.0.0.1。
