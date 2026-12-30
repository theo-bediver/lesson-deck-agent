# Scheduled tasks and the fixed lesson folder (design, v0.3)

## Fixed lesson folder

The teacher picks one folder once (Settings). Everything lives there, so both the teacher and scheduled runs know where to look.

```
LessonDeckAgent/                 ← fixed root, e.g. D:\LessonDeckAgent
├─ Inbox/                        ← one sub-folder or one file per lesson to prepare
│   └─ 2026-12-15 Viruses/       ← requirements.docx, textbook pages, images, optional task.md
├─ Templates/                    ← default.pptx = the teacher's usual template
├─ Plan/                         ← optional weekly plan / timetable (xlsx, docx, md)
├─ Done/                         ← one folder per finished lesson: PPT, flow card, report.md
├─ Review/                       ← lessons that could not be finished, with the questions to answer
└─ .agent/                       ← run logs, task state (hidden)
```

With the Chinese interface these folders get Chinese names; the mapping is `Layout.Names` in
`src/LessonDeck.Core/Lessons/Workspace.cs`.

`task.md` (optional, plain language) can set the subject, grade, duration, language, template or
"interactive: yes". Anything missing falls back to the teacher's memory.

## Task types

| Task | Trigger | What it does |
|---|---|---|
| Inbox auto-prep | daily at a set time (default 22:00) | Prepares every new item in Inbox/ |
| Weekly prep from plan | weekly (default Sunday 20:00) | Reads Plan/, finds next week's lessons, creates Inbox items, then runs auto-prep |
| Morning summary | daily 07:00 | Shows a summary card when the app opens: what is ready, what needs answers |

## Unattended run flow

```
trigger (Windows Task Scheduler → LessonDeckAgent.exe --run-task <id>)
  │
  ├─ lock (skip if another run is active) → open run log in .agent/
  ├─ scan Inbox/ → list new items (not in Done/ or Review/, not already started)
  │
  └─ for each item:
       1. read materials (read_document) + task.md + memory
       2. check essentials (subject, grade, topic, duration)
            missing & not in memory → write Review/<item>/questions.md, move on
       3. outline only → written to Review/<item>/outline.md; the run stops here for this lesson
          … the teacher confirms in the app: "build now" (in the chat) or "build tonight" (next run) …
       4. (next run, confirmed lessons) write slides in batches → validation errors fixed by the model
       5. render PPT + flow card (+ interactive pages when requested)
       6. self-check: overflow, minutes vs duration, missing notes, fact-check list
       7. write report.md: storyline, slide list, issues, "facts to verify", tokens/cost
       8. move to Done/<date topic>/ ; never overwrite existing files (add -2, -3…)
  │
  ├─ budget guard: stop when the run exceeds the token/cost limit set in Settings
  └─ notify: Windows notification + summary card next time the app opens
```

Rules for unattended mode (in the system prompt and enforced by tools):
- Never ask questions mid-run; record them in Review/ instead.
- Never delete or overwrite the teacher's files; only write inside Done/, Review/ and .agent/.
- Every generated deck is a draft for the teacher to check; the report lists facts to verify.

## Why Windows Task Scheduler

The app does not need to stay open: the task runs the exe headless at the set time, even after a reboot.
The app's Schedule page creates/updates/deletes the Windows tasks (`schtasks`), shows the next run and the
last result, and has a "Run now" button. If the computer was off at the scheduled time, the task runs at next login.
