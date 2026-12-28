# 备课助手 · Lesson Deck Agent

[![Build Windows exe](https://github.com/theo-bediver/lesson-deck-agent/actions/workflows/build-windows.yml/badge.svg)](https://github.com/theo-bediver/lesson-deck-agent/actions/workflows/build-windows.yml)

[中文](#中文) | [English](#english)

## 中文

一个帮初中生物老师做课件的桌面 Agent。老师说清楚要上什么课、拖进课程要求和自己的 PPT 模板，它先出大纲，老师确认后生成**带讲课备注的 PPT** 和**一页纸讲课流程卡**，并且会**记住这位老师的习惯**，越用越顺手。

C# / .NET 8 编写，单个 Windows exe，不需要安装 Python 或 .NET。模型用国内能直接访问的 DeepSeek（也支持通义千问或任何 OpenAI 兼容接口）。

> 项目状态：v0.4，个人项目，仍在迭代。目前只有一位真实用户（一位初中生物老师）在试用，下面的“当前局限”一节如实列出了还没做好的地方。

### 背景与问题

这个项目源于身边一位初中生物老师的真实需求：每周要为好几节课做 PPT，费时间，而且她有自己的版式风格。她用不了海外的 AI 产品，也不会写提示词。

直接让大模型“做个 PPT”会稳定地出几类问题，尤其是便宜的国产模型：文字溢出版面、没有教学主线、每次都忘了老师上次说过的偏好。所以这个项目的核心思路是：**把容易出错的部分从模型手里拿走，交给代码**。

| 环节 | 谁负责 | 原因 |
|---|---|---|
| 理解需求、组织内容、写讲解和过渡语 | 模型 | 这是语言模型擅长的 |
| 版式、字号、对齐、不溢出 | 代码（`DeckRenderer.cs`，直接写 OpenXML） | 字号按文本框尺寸计算，放不下就把错误退回给模型拆页 |
| 每页字数、条目数、测验格式 | 代码校验（`Spec.cs`） | 不合格的内容带着具体错误信息退回模型修改 |
| 流程：大纲 → 老师确认 → 分批写 → 生成 → 自检 | 系统提示词 + 工具设计 | 把大任务拆成弱模型也能做好的小步 |
| 记住老师 | 记忆模块（`Memory.cs`） | 每轮对话后提炼稳定偏好，下次注入；老师可以查看和删除 |

### 架构

```
LessonDeckAgent.exe (src/LessonDeck.App)   WPF 窗口 → Edge WebView2 显示界面
     │  界面：src/LessonDeck.Core/Web/index.html（中/英），进度用 SSE 实时推送
本地 HTTP 服务（Server/HttpServer.cs + Api.cs，只监听 127.0.0.1，校验 Origin）
     │
Agent 循环（Agent.cs）  模型 ⇄ 工具，直到给出最终答复
     │            │
  LlmClient     工具（Tools/ToolBox.cs）
 （OpenAI 兼容， ├─ list_files / read_document   读课程要求、教材（txt/md/docx/pdf/pptx）
  回传 DeepSeek  ├─ inspect_template             分析老师的模板（版式、配色、字体）
  reasoning_     ├─ set_outline / write_slides   先大纲，再分批写内容（逐批校验）
  content）      ├─ view_deck / delete_slides
                 ├─ render_deck                  生成 PPT + 流程卡 + 版面检查（不依赖 Office）
                 ├─ remember / forget            记忆
                 ├─ 技能、收件箱、定时任务相关工具（Skills/、Lessons/）
                 └─ mcp__<server>__<tool>         外部 MCP server 的工具（Mcp/，只在对话中可用）
```

### 技术亮点

- **手写 Agent 循环与工具调用**：不依赖 LangChain 等框架，自己实现“模型 → 工具 → 结果回填”的循环，带最大步数和 token 预算保护；预算耗尽时会移除未应答的 tool_call，避免下一次请求格式错误（`Agent.cs`）。
- **兼容 DeepSeek 思考模式下的工具调用**：DeepSeek 思考模式返回的 `reasoning_content` 在多轮工具调用中必须回传，否则接口报错，`Llm.cs` 专门处理了这一点。
- **“代码兜底”的内容校验**：为 8 种页面类型定义字段与长度上限（中文字符按 1、拉丁字符按 0.55 计宽），校验失败时把具体错误返回给模型自我修正，而不是寄希望于模型一次写对（`Spec.cs`）。
- **零依赖生成 PPTX**：自己实现了 OPC（.pptx/.docx 背后的 zip + XML 格式）读写，直接套用老师的模板版式并按文本框尺寸计算字号，不需要 Office 或 OpenXML SDK（`Render/OpcPackage.cs`、`DeckRenderer.cs`）。核心库除可选的 PDF 解析（PdfPig）外没有任何 NuGet 依赖，可在 Linux 上构建和测试。
- **长期记忆**：每轮结束后用一次额外的模型调用提炼老师“稳定、明确说过的”偏好，合并去重后注入下一次的系统提示词，界面上可以查看和删除（`Memory.cs`）。
- **无人值守的定时备课**：通过 Windows 任务计划程序在软件关闭时也能运行：夜里只拟大纲，老师确认后再生成；信息不全的课进“待确认”并附上问题；每次运行有 token 预算（`Lessons/`）。
- **技能框架（Skills）**：可以加载 SKILL.md 形式的外部工作流，例如把开源的 [PPT Master](https://github.com/hugohe3/ppt-master)（MIT）作为可选“精美模式”。技能只拿到受限工具：只能读技能和备课文件夹、只能写 `projects/` 下、只能运行技能自带的脚本，路径都做了越界检查（`Skills/SkillManager.cs`）。
- **可测试性与 CI**：用离线假模型（`FakeLlm.cs`）跑完整的 Agent 流程，36 个测试覆盖 Agent 流程、渲染、HTTP 服务、定时任务、技能和 MCP。每次推送 `main` 都会在 GitHub Actions 上测试、打包 exe，并真正启动 exe 做冒烟测试（打开窗口、等 WebView2 界面就绪），同时验证任务计划程序使用的无界面入口。
- **手写 MCP client**：不用 SDK，自己实现 MCP 的 stdio 传输（JSON-RPC 2.0，一行一条消息）：`initialize` 握手、`tools/list` 分页、`tools/call`，后台线程按 id 匹配回复，同时处理 server 发来的通知和 `ping`。外部工具以 `mcp__<server>__<tool>` 的名字和内置工具放在一起，Agent 循环不用改；无人值守的定时任务里不开放外部工具（`Mcp/`）。
- **迭代过程**：v0.1–v0.3 用 Python（FastAPI 本地服务 + pywebview 窗口 + PyInstaller 打包），v0.4 为了启动速度和单文件分发改用 C# / .NET 8 重写。Python 版本保留在 git 历史中（提交 `4b47d60`）。

### 当前局限

- **版式偏基础**：内置引擎能保证“不溢出、结构清楚”，但离老师自己精心设计的课件还有差距；目前还不能复用老师模板里已经设计好的具体页面。
- **没有视觉自检**：版面检查基于文本尺寸估算，还不能把幻灯片渲染成图片让多模态模型检查（默认的 DeepSeek 没有视觉能力）。
- **没有图片管线**：不会自动找图或生成图，生物课需要的真实照片还得老师自己提供。
- **只在 Windows 上运行**：桌面外壳依赖 WPF 和 WebView2；核心库是跨平台的。
- **缺少评估**：目前只有一位老师的试用反馈，还没有一个可以对比不同模型、不同提示词效果的评测集。

### 路线图

- [x] v0.1：套用模板生成 PPT、讲课备注、流程卡、记忆、本地界面
- [x] v0.2：桌面窗口、系统文件选择框、中英文界面
- [x] v0.3：固定备课文件夹、定时备课、技能框架、PPT Master 精美模式
- [x] v0.4：C# / .NET 8 重写（秒开、单 exe），新界面，支持 DeepSeek 思考模式
- [ ] v0.5：复用老师模板里的原型页（克隆页面再替换文字和图片）；幻灯片预览；渲染成图片后用视觉模型自检
- [ ] v0.6：互动组件（拖拽分类、过程模拟、小测）以离线 HTML 形式链接进课件
- [ ] v0.7：从老师对课件的修改中学习；课后反馈；题库
- [ ] 基于真实老师反馈的评测集，用来比较模型和提示词

### 接入 MCP 工具

在 `%APPDATA%\LessonDeckAgent\mcp.json` 里写上要用的 MCP server（格式和 Claude Desktop 一样），重启软件后，对话中的 Agent 就能调用这些工具：

```json
{
  "mcpServers": {
    "everything": { "command": "npx", "args": ["-y", "@modelcontextprotocol/server-everything"] }
  }
}
```

不打开界面也能单独检查一个 server（需要 .NET 8 SDK；上面的例子还需要 Node.js）：

```bash
dotnet run --project tools/McpProbe -- npx -y @modelcontextprotocol/server-everything                    # 连接并列出工具
dotnet run --project tools/McpProbe -- npx -y @modelcontextprotocol/server-everything --call get-sum a=2 b=3   # 调用一个工具
dotnet run --project tools/McpProbe -- --config                                                           # 检查 mcp.json 里的全部 server
```

### 运行与开发

```bash
dotnet run --project tests/LessonDeck.Tests            # 运行全部测试（离线假模型，不联网）
dotnet run --project tests/LessonDeck.Tests -- serve   # 用假模型在 http://127.0.0.1:8795 打开界面
dotnet publish src/LessonDeck.App -c Release -r win-x64 -o dist   # Windows：打包成单个 exe
```

**老师使用（Windows）**：在 Actions → Build Windows exe → Artifacts 下载 `LessonDeckAgent.exe`，双击打开；第一次会弹出设置，填 DeepSeek 的 API Key 并测试连接。之后说要上什么课、把材料拖进来即可，生成的文件在“文档\LessonDeckAgent\已完成”。定时备课的文件夹约定见 [docs/scheduled-tasks.md](docs/scheduled-tasks.md)。

**隐私**：API Key、记忆、会话和日志只保存在本机 `%APPDATA%\LessonDeckAgent`；本地服务只监听 127.0.0.1；只有对话内容会发送给模型服务商。

## English

A Windows desktop agent that helps a junior-high biology teacher build lesson slides. The teacher describes the lesson and drops in the course requirements and their own PPT template; the agent proposes an outline, and after the teacher confirms it, produces a **deck with speaker notes** and a **one-page lesson flow card**. It **remembers each teacher's preferences** across sessions.

Written in C# / .NET 8 and shipped as one self-contained exe. It uses DeepSeek by default (reachable from mainland China) or any OpenAI-compatible API.

> Status: v0.4, a personal project with one real user so far. See *Limitations* below.

**Core idea: move what weak models get wrong out of the model and into code.** The model writes content; code computes layout and font sizes (raw OpenXML, no Office needed), validates every field's length and count against a schema, and sends concrete errors back to the model to fix. The task is split into outline → confirm → write in batches → render → self-check.

**Highlights**
- Hand-written agent loop (no framework) with step and token budgets; handles DeepSeek thinking-mode `reasoning_content` across tool calls.
- Schema validation with CJK-aware width units, and self-correction through tool errors.
- Dependency-free PPTX generation: a small Open Packaging Conventions reader/writer that reuses the teacher's template layouts and fits text to placeholder size.
- Long-term memory extracted after each turn, visible and deletable by the teacher.
- Unattended scheduled runs via Windows Task Scheduler, with token budgets and a review queue.
- A sandboxed skills framework (SKILL.md workflows), used to plug in [PPT Master](https://github.com/hugohe3/ppt-master) (MIT) as an optional design engine.
- A hand-written MCP client (stdio JSON-RPC: initialize, paginated tools/list, tools/call, server notifications and pings). Tools from servers in `mcp.json` appear to the agent as `mcp__<server>__<tool>` in chat; unattended runs never get them. `tools/McpProbe` checks a server from the command line.
- 36 tests against an offline fake model, including a fake MCP server run as a child process; CI builds the exe and smoke-tests the real window and the headless entry point on every push.
- v0.1–v0.3 were Python; v0.4 is a rewrite in C# for fast start-up and single-file distribution (Python version kept in history, commit `4b47d60`).

**Limitations**: basic layouts (cannot yet reuse the teacher's own designed slides), no rendered visual self-check, no image pipeline, Windows-only shell, and no evaluation set yet.

**Roadmap**: prototype-slide reuse from the teacher's decks, slide preview and visual self-check (v0.5); interactive offline HTML components (v0.6); learning from the teacher's edits and after-class feedback (v0.7); an evaluation set built from real feedback.
