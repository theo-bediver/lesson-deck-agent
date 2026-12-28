# Roadmap

## Done
- v0.1: template-aware PPT, speaker notes, flow card, memory, local UI
- v0.2: desktop window, native file/folder pickers, Chinese/English UI
- v0.3: fixed lesson folder (Inbox / Templates / Plan / Done / Review, see scheduled-tasks.md), unattended mode with
  Windows Task Scheduler, run reports and budget guard, skills framework, PPT Master (MIT) as an optional design engine
- v0.4: rewritten in C# / .NET 8 (one self-contained exe, fast start), new interface, DeepSeek thinking-mode tool calls

## v0.5 — look like the teacher's own slides
- MCP client: tools from external MCP servers (mcp.json) usable in chat — first step done (connect, list, call)
- Reuse the teacher's own designed slides: clone prototype slides from her decks and replace text and images
- Slide preview inside the app
- Visual self-check: render slides to images (PowerPoint COM when installed) and review overflow / blank slides
  with a vision-capable model

## v0.6 — classroom interactivity
- Interactive component library: drag-to-classify, process simulation, quiz, 3D viewer → offline HTML linked from the deck

## v0.7 — learning from the teacher
- Learn from edits: compare the teacher's edited PPT with the generated one, store recurring corrections in memory
- After-class feedback prompt ("what worked?") feeding memory
- Question bank and reuse across lessons; cost tracking per lesson; auto-update

## Ongoing
- An evaluation set built from real teacher feedback, to compare models and prompts
