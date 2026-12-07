using System.Text.Json.Nodes;
using LessonDeck.Skills;
using LessonDeck.Tools;

namespace LessonDeck.Lessons;

/// <summary>
/// Unattended runs, started by Windows Task Scheduler (LessonDeckAgent.exe --run-task id) or "Run now".
/// Inbox task: new items → outline phase only; confirmed items → generate phase (write, render, report, move to Done).
/// Weekly plan task: read the Plan folder, create inbox items for next week, then outline them.
/// Nothing is generated without the teacher's confirmation of the outline.
/// </summary>
public sealed class Runner
{
    const string OutlinePhase = """
        # UNATTENDED RUN — OUTLINE PHASE
        The teacher is not present. Prepare only the outline for the lesson below.
        1. Read every material file listed below (read_document) and the task notes.
        2. Call set_outline once (all slides, types, titles, goals, storyline, total_minutes, language).
           Template: {template}
        3. Do NOT write slide content and do NOT render. The teacher will confirm the outline in the app first.
        4. If essential information (subject, grade, topic, duration) is missing and not in memory, call request_info with 1-3 questions instead of guessing.
        Finish with one short sentence for the teacher.

        Lesson: {name}
        Material files: {files}
        Task notes:
        {task}
        """;

    const string GeneratePhase = """
        # UNATTENDED RUN — GENERATE PHASE
        The teacher has confirmed the outline{notes}. The teacher is not present: do not ask questions.
        Write every slide with write_slides (3-6 per call, all fields), then call render_deck, fix any issues and render again if needed.
        Finish with a two-sentence summary for the teacher.
        """;

    const string PlanPhase = """
        # UNATTENDED RUN — WEEKLY PLANNING
        The teacher is not present. Read the teaching plan documents listed below and find the lessons scheduled between {start} and {end}.
        Call list_inbox first to avoid duplicates. For each lesson, call create_inbox_item with a folder name starting with its date
        (YYYY-MM-DD) and a task description: subject, grade, topic, textbook pages, duration, language, any special requests.
        Do not create items for lessons outside the period. Finish with a short list of what you created.

        Plan documents: {files}
        """;

    readonly Settings _s;
    readonly string _lang;
    public Layout Layout { get; }
    readonly TaskStore _store;
    readonly Memory _memory;
    readonly string _sessions;
    readonly ILlm _llm;
    readonly Action<JsonObject> _emit;
    public JsonObject Summary { get; } = new()
    {
        ["outlined"] = new JsonArray(), ["needs_info"] = new JsonArray(), ["generated"] = new JsonArray(),
        ["failed"] = new JsonArray(), ["created"] = new JsonArray(), ["budget_hit"] = false,
    };

    public Runner(Settings s, ILlm llm, Action<JsonObject>? emit = null)
    {
        _s = s;
        _lang = s.UiLang();
        Layout = s.Layout();
        _store = new TaskStore(Layout);
        _memory = new Memory(Path.Combine(Settings.DataDir(), "memory.json"));
        _sessions = Path.Combine(Settings.DataDir(), "sessions");
        _llm = llm;
        _emit = emit ?? (_ => { });
    }

    void Note(string key, string name) => Summary.ArrOf(key).Add(name);
    long BudgetLeft => Math.Max(0, _s.RunBudgetTokens - _llm.UsedTokens);

    Ctx MakeCtx(Session sess, string mode, string item = "")
    {
        var engine = "";
        if (mode == "generate" && _s.Engine != "" && _s.Engine != "fast" && SkillManager.Status(_s.Engine).Bool("ready")) engine = _s.Engine;
        return new Ctx
        {
            Workspace = Layout.Root, Session = sess, Memory = _memory, UiLang = _lang, DoneDir = Layout.Done, Mode = mode, Item = item, Engine = engine,
        };
    }

    string TemplateHint()
    {
        var t = Layout.DefaultTemplate();
        return t != null ? Layout.Rel(t) : "(none: use the built-in theme unless the materials include a .pptx template)";
    }

    public void Outline(string name)
    {
        var sess = new Session(_sessions) { Title = name };
        _store.Set(name, ("status", ItemStatus.Generating), ("session_id", sess.Id), ("message", ""));
        var ctx = MakeCtx(sess, "outline", name);
        var questions = new List<string>();
        ctx.OnInfoNeeded = questions.AddRange;
        var files = Items.Files(Layout, name).Select(Layout.Rel).ToList();
        var task = Items.ReadTaskNotes(Layout, name);
        var prompt = OutlinePhase.Replace("{template}", TemplateHint()).Replace("{name}", name)
            .Replace("{files}", files.Count > 0 ? string.Join(", ", files) : "(none)").Replace("{task}", task == "" ? "(none)" : task);
        var agent = new Agent(_llm, sess, _memory, ctx, _emit, reflect: false, extraSystem: prompt, budgetTokens: _s.RunBudgetTokens);
        var reply = agent.Run($"[Scheduled run] Prepare the outline for: {name}");
        if (agent.StoppedForBudget) Summary["budget_hit"] = true;
        var folder = Path.Combine(Layout.Review, name);
        bool en = _lang == "en";
        if (questions.Count > 0)
        {
            Directory.CreateDirectory(folder);
            var head = en ? "Information needed from the teacher" : "需要老师补充的信息";
            File.WriteAllText(Path.Combine(folder, en ? "questions.md" : "问题.md"),
                $"# {name} — {head}\n\n" + string.Join("\n", questions.Select(q => "- " + q)) + "\n");
            _store.Set(name, ("status", ItemStatus.NeedsInfo), ("message", string.Join("\n", questions)));
            Note("needs_info", name);
        }
        else if (sess.Slides.Count > 0)
        {
            Directory.CreateDirectory(folder);
            var lang = sess.Meta.Has("language") ? sess.Meta.Str("language") : _lang;
            File.WriteAllText(Path.Combine(folder, en ? "outline.md" : "大纲.md"), Items.OutlineMarkdown(sess.Deck, lang));
            _store.Set(name, ("status", ItemStatus.OutlineReady), ("message", Cut(reply, 300)));
            Note("outlined", name);
        }
        else
        {
            _store.Set(name, ("status", ItemStatus.Failed), ("message", reply == "" ? "No outline produced." : Cut(reply, 300)));
            Note("failed", name);
        }
    }

    static string Cut(string s, int n) => s.Length > n ? s[..n] : s;

    public void Generate(string name, string notes = "")
    {
        var it = _store.Get(name);
        var sid = it.Str("session_id");
        var sess = new Session(_sessions, sid == "" ? null : sid);
        _store.Set(name, ("status", ItemStatus.Generating));
        var ctx = MakeCtx(sess, "generate", name);
        List<string>? files = null, issues = null;
        ctx.OnRendered = (f, i) => { files = f; issues = i; };
        var agent = new Agent(_llm, sess, _memory, ctx, _emit, reflect: false,
            extraSystem: GeneratePhase.Replace("{notes}", notes != "" ? $" with these notes: {notes}" : ""), budgetTokens: _s.RunBudgetTokens);
        agent.Run("[Scheduled run] The outline is confirmed. Please build the deck now.");
        if (agent.StoppedForBudget) Summary["budget_hit"] = true;
        if (files is { Count: > 0 })
        {
            Finish(Layout, _store, name, sess, files, issues ?? [], _llm.UsedTokens, _lang);
            Note("generated", name);
        }
        else
        {
            _store.Set(name, ("status", ItemStatus.Failed), ("message", "The deck was not rendered."));
            Note("failed", name);
        }
    }

    public void Plan()
    {
        var files = Directory.EnumerateFiles(Layout.Plan, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetFileName(f).StartsWith("~$")).Select(Layout.Rel).Order().ToList();
        if (files.Count == 0) return;
        var today = DateTime.Today;
        int days = ((int)DayOfWeek.Monday - (int)today.DayOfWeek + 7) % 7;
        var start = today.AddDays(days == 0 ? 7 : days); // next Monday
        var end = start.AddDays(6);
        var sess = new Session(_sessions) { Title = $"Plan {start:yyyy-MM-dd}" };
        var ctx = MakeCtx(sess, "plan");
        ctx.OnNewItem = CreateItem;
        var agent = new Agent(_llm, sess, _memory, ctx, _emit, reflect: false,
            extraSystem: PlanPhase.Replace("{start}", start.ToString("yyyy-MM-dd")).Replace("{end}", end.ToString("yyyy-MM-dd"))
                .Replace("{files}", string.Join(", ", files)),
            budgetTokens: _s.RunBudgetTokens);
        agent.Run("[Scheduled run] Create next week's lessons from the plan.");
    }

    string CreateItem(string name, string task)
    {
        var safe = new string(name.Where(c => !"<>:\"/\\|?*".Contains(c) && c >= 0x20).ToArray()).Trim().TrimEnd('.');
        if (safe.Length > 60) safe = safe[..60];
        if (safe == "") safe = "lesson";
        var folder = Path.Combine(Layout.Inbox, safe);
        if (Directory.Exists(folder)) return safe + " (already exists)";
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, _lang == "en" ? "task.md" : "任务.md"), task.Trim() + "\n");
        Note("created", safe);
        return safe;
    }

    public JsonObject Run(string kind)
    {
        if (kind == "plan") Plan();
        foreach (var name in _store.ScanInbox())
        {
            if (BudgetLeft <= 0) { Summary["budget_hit"] = true; break; }
            var it = _store.Get(name);
            var st = it.Str("status");
            try
            {
                if ((st == ItemStatus.New || st == ItemStatus.Failed) && !it.Bool("tried_outline"))
                {
                    _store.Set(name, ("tried_outline", true));
                    Outline(name);
                }
                else if (st == ItemStatus.Confirmed) Generate(name, it.Str("notes"));
            }
            catch (Exception e) // one bad lesson must not stop the others
            {
                Log.Write($"item {name} failed: {e}");
                _store.Set(name, ("status", ItemStatus.Failed), ("message", $"{e.GetType().Name}: {e.Message}"));
                Note("failed", name);
            }
        }
        Summary["tokens"] = _llm.UsedTokens;
        return Summary;
    }

    /// <summary>After a deck is rendered for an inbox item: write the report, move materials, mark done.</summary>
    public static void Finish(Layout layout, TaskStore store, string name, Session sess, List<string> files, List<string> issues, long usage, string lang)
    {
        var deckFolder = Path.GetDirectoryName(Path.Combine(layout.Root, files[0]))!;
        var lessonLang = I18n.Norm(sess.Meta.Has("language") ? sess.Meta.Str("language") : lang);
        var report = Items.Unique(Path.Combine(deckFolder, lessonLang != "en" ? "备课报告.md" : "report.md"));
        File.WriteAllText(report, Items.ReportMarkdown(sess.Deck, files, issues, usage, lessonLang));
        Items.MoveToDone(layout, name, deckFolder, lessonLang);
        var review = Path.Combine(layout.Review, name);
        try { if (Directory.Exists(review)) Directory.Delete(review, true); } catch (IOException) { }
        store.Set(name, ("status", ItemStatus.Done), ("outputs", J.Strs(files.Append(layout.Rel(report)))), ("message", ""));
    }

    /// <summary>Entry point for Windows Task Scheduler and the Run-now button.</summary>
    public static JsonObject RunTask(string taskId, Settings? settings = null, Func<ILlm>? llmFactory = null)
    {
        var s = settings ?? Settings.Load();
        var sched = s.Schedules.FirstOrDefault(x => x.Id == taskId) ?? new Schedule { Id = taskId, Kind = "inbox" };
        var lay = s.Layout();
        var record = new JsonObject { ["task"] = taskId, ["kind"] = sched.Kind, ["started"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") };
        using (var lk = RunLock.TryTake(Path.Combine(lay.Agent, "run.lock")))
        {
            if (lk == null) record["result"] = "skipped: another run is active";
            else
            {
                try
                {
                    var llm = llmFactory != null ? llmFactory() : new LlmClient(s);
                    var r = new Runner(s, llm);
                    foreach (var (k, v) in r.Run(sched.Kind)) record[k] = v?.DeepClone();
                    record["result"] = "ok";
                }
                catch (Exception e)
                {
                    record["result"] = $"error: {e.GetType().Name}: {e.Message}";
                    Log.Write(e.ToString());
                }
            }
        }
        record["finished"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        File.WriteAllText(Path.Combine(lay.Agent, "runs", $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{taskId}.json"), J.Dump(record, true));
        NotifySummary(record, s.UiLang());
        return record;
    }

    public static JsonArray LastRuns(Settings s, int n = 10)
    {
        var folder = Path.Combine(s.Layout().Agent, "runs");
        var outp = new JsonArray();
        foreach (var p in Directory.GetFiles(folder, "*.json").OrderByDescending(x => x, StringComparer.Ordinal).Take(n))
            if (J.Parse(File.ReadAllText(p)) is JsonObject o) outp.Add(o);
        return outp;
    }

    static void NotifySummary(JsonObject record, string lang)
    {
        int o = record.ArrOf("outlined").Count, q = record.ArrOf("needs_info").Count, g = record.ArrOf("generated").Count;
        var ok = record.Str("result").StartsWith("ok");
        if (o + q + g == 0 && ok) return;
        var msg = lang == "en"
            ? $"{o} outline(s) to confirm, {q} lesson(s) need info, {g} deck(s) ready."
            : $"{o} 节课的大纲等你确认，{q} 节需要补充信息，{g} 份课件已完成。";
        if (!ok) msg = record.Str("result");
        Notify.Toast(I18n.T("notify_title", lang) + " · Lesson Deck Agent", msg);
    }
}

/// <summary>Only one unattended run at a time. A lock older than 3 hours is considered stale.</summary>
public sealed class RunLock : IDisposable
{
    readonly string _path;
    RunLock(string path) => _path = path;

    public static RunLock? TryTake(string path)
    {
        if (File.Exists(path) && DateTime.Now - File.GetLastWriteTime(path) < TimeSpan.FromHours(3)) return null;
        File.WriteAllText(path, Environment.ProcessId.ToString());
        return new RunLock(path);
    }

    public static bool Active(string path) => File.Exists(path) && DateTime.Now - File.GetLastWriteTime(path) < TimeSpan.FromHours(3);

    public void Dispose()
    {
        try { File.Delete(_path); } catch (IOException) { }
    }
}
