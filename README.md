# Lesson Deck Agent

[![Build Windows exe](https://github.com/theo-bediver/lesson-deck-agent/actions/workflows/build-windows.yml/badge.svg)](https://github.com/theo-bediver/lesson-deck-agent/actions/workflows/build-windows.yml)

A desktop agent that helps a junior-high biology teacher build lesson slides. The teacher describes the lesson and drops in the course requirements and their own PPT template. The agent proposes an outline and, once the teacher confirms it, produces a **deck with speaker notes** and a **one-page lesson flow card**. It **remembers the teacher's preferences** across sessions.

Written in C# / .NET 8 and shipped as a single Windows exe, with no Python or .NET install needed. It uses DeepSeek by default, which is directly reachable from mainland China, and also supports Qwen or any OpenAI-compatible API. The app interface is available in Chinese and English.

> Status: v0.4, a personal project still in progress. One real user (a junior-high biology teacher) is trying it so far. See [Limitations](#limitations) for what is not done yet.

## Background

The project started from a real need: a biology teacher who builds slides for several lessons every week, has her own visual style, cannot use overseas AI products, and does not write prompts.

Asking a model to "make a deck" fails in predictable ways, especially with cheaper models: text overflows the slide, there is no storyline, and preferences are forgotten every time. The core idea is therefore to **move what models get wrong out of the model and into code**.

| Step | Owner | Why |
|---|---|---|
| Understanding the request, organising content, writing explanations and transitions | Model | This is what language models are good at |
| Layout, font size, alignment, no overflow | Code (`DeckRenderer.cs`, raw OpenXML) | Font sizes are computed from the text box; content that cannot fit is reported back so the model splits the slide |
| Word counts, item counts, quiz format | Code validation (`Spec.cs`) | Invalid content goes back to the model with specific errors to fix |
| Workflow: outline → teacher confirms → write in batches → render → self-check | System prompt and tool design | Splits a big task into steps a weaker model can handle |
| Remembering the teacher | Memory (`Memory.cs`) | Durable preferences are extracted after each turn and used next time; the teacher can view and delete them |

## Architecture

```
LessonDeckAgent.exe (src/LessonDeck.App)   WPF window → Edge WebView2 showing the UI
     │  UI: src/LessonDeck.Core/Web/index.html (zh / en), live progress over server-sent events
Local HTTP server (Server/HttpServer.cs + Api.cs, 127.0.0.1 only, checks Origin)
     │
Agent loop (Agent.cs)   model ⇄ tools until a final answer
     │            │
  LlmClient     Tools (Tools/ToolBox.cs)
 (OpenAI-        ├─ list_files / read_document   course requirements, textbook pages (txt/md/docx/pdf/pptx)
  compatible;    ├─ inspect_template             the teacher's template (layouts, colours, fonts)
  returns        ├─ set_outline / write_slides   outline first, then content in validated batches
  DeepSeek       ├─ view_deck / delete_slides
  reasoning_     ├─ render_deck                  PPT + flow card + layout check (no Office needed)
  content)       ├─ remember / forget            memory
                 └─ skills, inbox and scheduling tools (Skills/, Lessons/)
```

## Technical highlights

- **Hand-written agent loop and tool calling.** No LangChain or similar framework. The loop has a step limit and a token budget; when the budget runs out it removes unanswered tool calls so the next request stays valid (`Agent.cs`).
- **Tool calls in DeepSeek's thinking mode.** The `reasoning_content` it returns must be sent back across tool-calling turns, or the API rejects the request (`Llm.cs`).
- **Validation in code.** Eight slide types each define their fields and length limits (a Chinese character counts as 1, a Latin letter as 0.55). Failures return specific errors so the model can correct itself (`Spec.cs`).
- **PPTX generation without Office or the OpenXML SDK.** A small reader/writer for Open Packaging Conventions (the zip + XML format behind .pptx and .docx) reuses the teacher's template layouts and fits text to each text box (`Render/OpcPackage.cs`, `DeckRenderer.cs`). Apart from the PDF reader (PdfPig), the core library has no NuGet dependencies, and it builds and tests on Linux.
- **Long-term memory.** An extra model call after each turn extracts preferences the teacher stated, merges them with existing ones, and adds them to the next system prompt (`Memory.cs`).
- **Unattended scheduled preparation.** Windows Task Scheduler can run the agent while the app is closed. At night it drafts outlines only, and builds a deck only after the teacher confirms. Lessons with missing information go to a review folder with questions. Every run has a token budget (`Lessons/`).
- **Skills framework.** Loads external workflows written as SKILL.md, such as the open-source [PPT Master](https://github.com/hugohe3/ppt-master) (MIT) as an optional design engine. A skill's tools can read only the skill and lesson folders, write only under `projects/`, and run only the skill's own scripts (`Skills/SkillManager.cs`).
- **Tests and CI.** 31 tests use an offline fake model (`FakeLlm.cs`) to cover the agent flow, rendering, HTTP server, scheduling and skills. Every push to `main` runs the tests, builds the exe, starts it and waits for the UI to be ready, then checks the headless entry point used by Task Scheduler.
- **Rewritten once.** v0.1–v0.3 were Python (FastAPI, pywebview, PyInstaller). v0.4 moved to C# / .NET 8 for faster start-up and single-file distribution. The Python version is in the git history (commit `4b47d60`).

## Limitations

- **Basic layouts.** The built-in engine keeps slides clear and free of overflow, but they are not as polished as the teacher's own. It cannot yet reuse individual slides she has already designed.
- **No visual self-check.** The layout check estimates text size. It does not render slides to images for a vision model to review (the default DeepSeek model has no vision).
- **No image pipeline.** It does not find or generate images, so the teacher supplies the real photos biology lessons need.
- **Windows only.** The desktop shell depends on WPF and WebView2; the core library is cross-platform.
- **No evaluation set.** Feedback comes from one teacher, and there is no benchmark yet for comparing models or prompts.

## Roadmap

- [x] v0.1: template-based PPT, speaker notes, flow card, memory, local UI
- [x] v0.2: desktop window, native file pickers, Chinese/English UI
- [x] v0.3: fixed lesson folder, scheduled preparation, skills framework, PPT Master design engine
- [x] v0.4: C# / .NET 8 rewrite (fast start, single exe), new interface, DeepSeek thinking mode
- [ ] v0.5: reuse slides from the teacher's own decks (clone a slide, replace text and images); slide preview; visual self-check with a vision model
- [ ] v0.6: interactive components (drag-to-classify, process simulation, quiz) as offline HTML linked from the deck
- [ ] v0.7: learn from the teacher's edits; after-class feedback; question bank
- [ ] An evaluation set built from real teacher feedback, to compare models and prompts

More detail in [docs/roadmap.md](docs/roadmap.md).

## Development

```bash
dotnet run --project tests/LessonDeck.Tests            # all tests (offline fake model, no network)
dotnet run --project tests/LessonDeck.Tests -- serve   # open the UI on http://127.0.0.1:8795 with the fake model
dotnet publish src/LessonDeck.App -c Release -r win-x64 -o dist   # Windows: one self-contained exe
```

## Using the app (Windows)

1. Download `LessonDeckAgent.exe` from **Actions → Build Windows exe → Artifacts** and double-click it.
2. On first run, Settings opens. Enter a DeepSeek API key and test the connection.
3. Describe the lesson and drag in your materials. Finished files are saved in the `Done` folder under `Documents\LessonDeckAgent` (the folder has a Chinese name when the interface is in Chinese).

See [docs/scheduled-tasks.md](docs/scheduled-tasks.md) for the folder layout used by scheduled preparation.

## Privacy

The API key, memory, sessions and logs are stored only on this computer, in `%APPDATA%\LessonDeckAgent`. The local server listens on 127.0.0.1 only. The conversation, including text the agent reads from the teacher's documents, is sent to the model provider.
