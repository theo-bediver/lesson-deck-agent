using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LessonDeck.Lessons;
using LessonDeck.Render;
using LessonDeck.Server;
using LessonDeck.Skills;
using LessonDeck.Tools;

namespace LessonDeck.Tests;

public static class SpecTests
{
    [Test]
    public static void WidthCountsChineseAsOne() => Assert.Equal(1 + 0.55 * 2, Spec.Width("病ab"));

    [Test]
    public static void ValidSampleSlidesPass()
    {
        int i = 0;
        foreach (var s in FakeTeacherLlm.Slides.OfType<JsonObject>())
        {
            s.Remove("index");
            var errs = Spec.Validate(i++, s);
            Assert.Equal(0, errs.Count, string.Join("; ", errs));
        }
    }

    [Test]
    public static void ErrorsAreConcrete()
    {
        var s = (JsonObject)J.Parse("""{"type":"bullets","title":"一二三四五六七八九十一二三四五六七八九十一二三四五六七八","bullets":[]}""")!;
        var errs = string.Join("\n", Spec.Validate(2, s));
        Assert.Contains("Slide 3: title is too long", errs);
        Assert.Contains("bullets has 0 items", errs);
        var q = (JsonObject)J.Parse("""{"type":"quiz","title":"t","questions":[{"q":"x","options":["a","b"],"answer":"b"}]}""")!;
        Assert.Contains("0-based index", string.Join("\n", Spec.Validate(0, q)));
        Assert.Contains("type 'chart' is not supported", string.Join("", Spec.Validate(0, new JsonObject { ["type"] = "chart" })));
    }

    [Test]
    public static void NotesCarryTeachingFields()
    {
        var quiz = (JsonObject)FakeTeacherLlm.Slides[5]!;
        var n = Spec.NotesText(quiz, "zh");
        Assert.Contains("【约 3 分钟】", n);
        Assert.Contains("第1题答案：C。只有 DNA 进入", n);
        Assert.Contains("过渡语：“最后我们来总结。”", n);
        Assert.Contains("Q2 answer: B.", Spec.NotesText(quiz, "en"));
    }
}

public static class RenderTests
{
    static JsonObject SampleDeck(string lang = "zh")
    {
        var deck = new JsonObject { ["meta"] = FakeTeacherLlm.Outline, ["slides"] = new JsonArray() };
        ((JsonObject)deck["meta"]!).Remove("slides");
        deck["meta"]!["language"] = lang;
        foreach (var s in FakeTeacherLlm.Slides.OfType<JsonObject>())
        {
            var c = (JsonObject)s.DeepClone();
            c.Remove("index");
            ((JsonArray)deck["slides"]!).Add(c);
        }
        return deck;
    }

    public static string RenderSample(string? template, string name)
    {
        var outp = Path.Combine(Program.Tmp, name + ".pptx");
        var (issues, layouts) = DeckRenderer.Render(SampleDeck(), template, outp, Program.Tmp);
        Assert.Equal(0, issues.Count, string.Join("; ", issues));
        Assert.True(layouts.Str("content") != "", "layout chosen");
        return outp;
    }

    [Test]
    public static void BuiltInDeckHasSlidesAndNotes()
    {
        var p = RenderSample(null, "builtin");
        using var z = ZipFile.OpenRead(p);
        var names = z.Entries.Select(e => e.FullName).ToHashSet();
        Assert.True(names.Contains("ppt/slides/slide7.xml") && !names.Contains("ppt/slides/slide8.xml"), "7 slides");
        Assert.True(names.Contains("ppt/notesSlides/notesSlide2.xml"), "notes");
        var text = Documents.Extract(p);
        Assert.Contains("病毒 = 蛋白质外壳 + 遗传物质", text);
        Assert.Contains("A. 整个噬菌体", text);
        var ct = new StreamReader(z.GetEntry("[Content_Types].xml")!.Open()).ReadToEnd();
        Assert.Contains("/ppt/slides/slide1.xml", ct);
    }

    [Test]
    public static void TemplateSlidesAreReplaced()
    {
        // a template made by our own built-in package with three old slides in it
        var tpl = RenderSample(null, "old-template");
        var p = RenderSample(tpl, "from-template");
        var text = Documents.Extract(p);
        Assert.Equal(7, text.Split("--- slide").Length - 1, "slide count");
        var info = TemplateInspector.Inspect(tpl);
        Assert.Equal(7, (int)info.Dbl("existing_slides")!, "existing slides seen");
        Assert.Equal("16:9", info.Str("slide_size"));
    }

    /// <summary>Optional: render with real templates listed in LDA_TEMPLATES (separated by ';'), for manual checks.</summary>
    [Test]
    public static void RealTemplates()
    {
        var list = Environment.GetEnvironmentVariable("LDA_TEMPLATES");
        if (string.IsNullOrEmpty(list)) return;
        int k = 0;
        foreach (var t in list.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var outp = Path.Combine(Program.Tmp, $"real{++k}.pptx");
            var (issues, layouts) = DeckRenderer.Render(SampleDeck(), t, outp, Program.Tmp);
            Console.WriteLine($"  {Path.GetFileName(t)} -> {outp} layouts={J.Dump(layouts)} issues={string.Join(" | ", issues)}");
            Console.WriteLine("  inspect: " + J.Dump(TemplateInspector.Inspect(t)));
        }
    }

    [Test]
    public static void ImageOnBulletsSlide()
    {
        var png = Path.Combine(Program.Tmp, "uploads", "cell.png");
        Directory.CreateDirectory(Path.GetDirectoryName(png)!);
        // 2x1 PNG
        File.WriteAllBytes(png, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAYAAAD0In+KAAAAEUlEQVR42mP8z8DwnwEIGAEACuYB/7Kqj8sAAAAASUVORK5CYII="));
        Assert.Equal((2, 1), ImageSize.Read(png)!.Value);
        var deck = SampleDeck();
        deck.ArrOf("slides")[3]!["image"] = "uploads/cell.png";
        var outp = Path.Combine(Program.Tmp, "img.pptx");
        var (issues, _) = DeckRenderer.Render(deck, null, outp, Program.Tmp);
        Assert.Equal(0, issues.Count, string.Join(";", issues));
        using var z = ZipFile.OpenRead(outp);
        Assert.True(z.Entries.Any(e => e.FullName == "ppt/media/image1.png"), "image stored");
    }

    [Test]
    public static void OverflowIsReported()
    {
        var deck = SampleDeck();
        var b = (JsonObject)deck.ArrOf("slides")[3]!;
        b["bullets"] = J.Strs(Enumerable.Repeat(string.Concat(Enumerable.Repeat("这是一条非常非常长的要点，用来测试放不下的情况。", 8)), 6));
        var (issues, _) = DeckRenderer.Render(deck, null, Path.Combine(Program.Tmp, "of.pptx"), Program.Tmp);
        Assert.True(issues.Any(i => i.StartsWith("Slide 4")), "overflow reported: " + string.Join(";", issues));
    }

    [Test]
    public static void FlowCardIsReadable()
    {
        var p = Path.Combine(Program.Tmp, "card.docx");
        FlowCard.Render(SampleDeck(), p, "zh");
        var text = Documents.Extract(p);
        Assert.Contains("病毒　讲课流程卡", text);
        Assert.Contains("共 7 页，约 20 分钟", text);
        Assert.Contains("“带着这个问题，先认识病毒有哪些种类。”", text);
    }

    [Test]
    public static void GbkTextIsDecoded()
    {
        var p = Path.Combine(Program.Tmp, "req.txt");
        File.WriteAllBytes(p, Encoding.GetEncoding(936).GetBytes("课程要求：七年级生物"));
        Assert.Equal("课程要求：七年级生物", Documents.ReadText(p));
    }
}

public static class AgentTests
{
    static (Agent agent, Session sess, Memory mem, Ctx ctx, List<JsonObject> events) Make(ILlm llm, string mode = "chat", long budget = 0)
    {
        var s = Settings.Load();
        var lay = s.Layout();
        var sess = new Session(Path.Combine(Settings.DataDir(), "sessions"));
        var mem = new Memory(Path.Combine(Settings.DataDir(), "memory.json"));
        var ctx = new Ctx { Workspace = lay.Root, Session = sess, Memory = mem, DoneDir = lay.Done, Mode = mode };
        var events = new List<JsonObject>();
        return (new Agent(llm, sess, mem, ctx, e => events.Add(e), budgetTokens: budget), sess, mem, ctx, events);
    }

    [Test]
    public static void OutlineThenBuild()
    {
        var (agent, sess, mem, _, ev) = Make(new FakeTeacherLlm());
        var r1 = agent.Run("七年级生物《病毒》，20 分钟");
        Assert.Contains("可以开始做了吗", r1);
        Assert.Equal(7, sess.Slides.Count);
        var r2 = agent.Run("可以，开始吧");
        Assert.Contains("做好了", r2);
        var pptx = Path.Combine(Settings.Load().Ws(), sess.Outputs[0]);
        Assert.True(File.Exists(pptx), "pptx exists " + pptx);
        Assert.True(sess.Outputs[0].StartsWith("已完成/病毒/"), sess.Outputs[0]);
        Assert.True(ev.Any(e => e.Str("type") == "files"), "files event");
        Assert.True(mem.Items.Count == 1 && mem.Items[0].Str("source") == "auto", "reflection saved one memory");
        // the session reloads from disk with the same deck
        var again = new Session(sess.Folder, sess.Id);
        Assert.Equal(7, again.Slides.Count);
        Assert.Equal(2, again.VisibleHistory().Count(h => h.Str("role") == "user"));
    }

    [Test]
    public static void BadArgumentsGoBackToTheModel()
    {
        int n = 0;
        var llm = new ScriptedLlm((msgs, tools) => ++n switch
        {
            1 => ScriptedLlm.ToolCall("write_slides", new JsonObject { ["slides"] = new JsonArray(new JsonObject { ["index"] = 1, ["type"] = "bullets" }) }),
            2 => ScriptedLlm.Say("fixed"),
            _ => ScriptedLlm.Say("{\"items\":[]}"),
        });
        var (agent, _, _, _, ev) = Make(llm);
        agent.Run("hi there");
        var toolMsg = llm.Calls[1].Last(m => m.Str("role") == "tool").Str("content");
        Assert.Contains("No outline yet", toolMsg);
        Assert.True(ev.Any(e => e.Str("type") == "tool_result" && !e.Bool("ok")), "failed tool reported");
    }

    [Test]
    public static void BudgetStopsTheRun()
    {
        var llm = new ScriptedLlm((m, t) => ScriptedLlm.ToolCall("view_deck", new JsonObject())) { TokensPerCall = 600 };
        var (agent, sess, _, _, _) = Make(llm, budget: 1000);
        agent.Run("go");
        Assert.True(agent.StoppedForBudget, "stopped");
        Assert.Equal(2, llm.Calls.Count);
        Assert.Equal("tool", sess.Messages[^1].Str("role"), "unanswered tool call removed");
    }

    [Test]
    public static void ReasoningContentIsKept()
    {
        int n = 0;
        var llm = new ScriptedLlm((msgs, tools) =>
        {
            n++;
            if (n == 1)
            {
                var m = ScriptedLlm.ToolCall("view_deck", new JsonObject());
                m["reasoning_content"] = "thinking…";
                return m;
            }
            return ScriptedLlm.Say("done");
        });
        var (agent, _, _, _, _) = Make(llm);
        agent.Run("ok");
        var second = llm.Calls[1];
        Assert.True(second.Any(m => m.Str("role") == "assistant" && m.Str("reasoning_content") == "thinking…"), "reasoning passed back");
    }

    [Test]
    public static void PhaseToolsAreRestricted()
    {
        var (_, _, _, ctx, _) = Make(new FakeTeacherLlm(), "outline");
        var names = ToolBox.SchemasFor(ctx).Select(s => s.ObjOf("function").Str("name")).ToHashSet();
        Assert.True(names.Contains("set_outline") && !names.Contains("render_deck") && !names.Contains("write_file"), string.Join(",", names));
        Assert.Contains("not available", ToolBox.Dispatch("render_deck", new JsonObject(), ctx).Str("error"));
    }
}

public static class LlmClientTests
{
    /// <summary>A fake OpenAI-compatible endpoint built on our own HTTP server.</summary>
    static (HttpServer srv, List<JsonObject> bodies) FakeApi(Func<int, (int status, string body)> reply)
    {
        var bodies = new List<JsonObject>();
        int n = 0;
        var srv = new HttpServer(r =>
        {
            lock (bodies) bodies.Add(r.Json());
            var (st, body) = reply(Interlocked.Increment(ref n));
            return Response.Text(body, st, "application/json");
        });
        srv.Start();
        return (srv, bodies);
    }

    [Test]
    public static void ParsesToolCallsAndUsage()
    {
        var (srv, bodies) = FakeApi(_ => (200, """
            {"choices":[{"message":{"role":"assistant","content":"","reasoning_content":"r1",
              "tool_calls":[{"id":"c1","type":"function","function":{"name":"view_deck","arguments":"{}"}}]}}],"usage":{"total_tokens":123}}
            """));
        using var _ = srv;
        var llm = new LlmClient(new Settings { ApiKey = "k", BaseUrl = srv.Url + "/v1", Model = "m" });
        var msgs = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "hi", ["display"] = "hi" });
        var m = llm.Chat(msgs, new JsonArray(new JsonObject { ["type"] = "function" }));
        Assert.Equal("r1", m.Str("reasoning_content"));
        Assert.Equal("view_deck", m.ArrOf("tool_calls")[0].ObjOf("function").Str("name"));
        Assert.Equal(123L, llm.UsedTokens);
        Assert.True(!bodies[0].ArrOf("messages")[0]!.AsObject().ContainsKey("display"), "display stripped");
        Assert.Equal("auto", bodies[0].Str("tool_choice"));
    }

    [Test]
    public static void RetriesThenExplainsErrors()
    {
        var (srv, bodies) = FakeApi(n => n == 1 ? (429, "{}") : (200, """{"choices":[{"message":{"content":"OK"}}]}"""));
        using (srv)
        {
            var llm = new LlmClient(new Settings { ApiKey = "k", BaseUrl = srv.Url, Model = "m" }) { Backoff = _ => TimeSpan.Zero };
            Assert.Equal("OK", llm.Chat(new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "x" })).Str("content"));
            Assert.Equal(2, bodies.Count);
        }
        var (srv2, _) = FakeApi(_ => (401, """{"error":{"message":"Authentication Fails"}}"""));
        using (srv2)
        {
            var llm = new LlmClient(new Settings { ApiKey = "k", BaseUrl = srv2.Url, Model = "m", Language = "en" });
            try { llm.Chat(new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "x" })); Assert.True(false, "should throw"); }
            catch (LlmException e) { Assert.Contains("API key is invalid", e.Message); }
        }
        try { _ = new LlmClient(new Settings { ApiKey = "" }); Assert.True(false, "no key should throw"); }
        catch (LlmException e) { Assert.Contains("API Key", e.Message); }
    }
}

public static class ServerTests
{
    static HttpClient Client(Api api) => new() { BaseAddress = new Uri($"http://127.0.0.1:{api.Port}") };

    [Test]
    public static void StateUploadAndChatStream()
    {
        var api = new Api { LlmFactory = _ => new FakeTeacherLlm() };
        using var srv = api.Start(0);
        using var c = Client(api);
        var state = J.Parse(c.GetStringAsync("/api/state").Result)!;
        Assert.Equal("deepseek", state.ObjOf("settings").Str("provider"));
        Assert.True(state.ObjOf("settings").Bool("has_key") && !state.ObjOf("settings").Str("api_key").Contains("sk-test"), "key masked");
        Assert.Contains("<html", c.GetStringAsync("/").Result);

        var form = new MultipartFormDataContent { { new ByteArrayContent("课程要求"u8.ToArray()), "files", "要求.txt" } };
        var up = J.Parse(c.PostAsync("/api/upload", form).Result.Content.ReadAsStringAsync().Result)!;
        Assert.Equal("要求.txt", up.ArrOf("saved")[0]!.GetValue<string>());

        var sid = J.Parse(c.PostAsync("/api/session/new", new StringContent("{}", Encoding.UTF8, "application/json")).Result.Content.ReadAsStringAsync().Result).Str("id");
        var body = J.Dump(new JsonObject { ["session_id"] = sid, ["text"] = "七年级生物《病毒》", ["attachments"] = J.Strs(["要求.txt"]) });
        var stream = c.PostAsync("/api/chat", new StringContent(body, Encoding.UTF8, "application/json")).Result.Content.ReadAsStringAsync().Result;
        var events = stream.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(l => J.Parse(l["data: ".Length..])!).ToList();
        Assert.True(events.Any(e => e.Str("type") == "deck"), "deck event");
        Assert.Equal("done", events[^1].Str("type"));
        var sess = J.Parse(c.GetStringAsync("/api/session/" + sid).Result)!;
        Assert.Equal(7, sess.ObjOf("deck").ArrOf("slides").Count);
        Assert.Contains("uploads/要求.txt", J.Dump(J.Parse(File.ReadAllText(Path.Combine(Settings.DataDir(), "sessions", sid + ".json")))));
    }

    [Test]
    public static void ForeignOriginsAreRejected()
    {
        var api = new Api();
        using var srv = api.Start(0);
        using var c = Client(api);
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/settings") { Content = new StringContent("{}", Encoding.UTF8, "text/plain") };
        req.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, c.Send(req).StatusCode);
        var req2 = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        req2.Headers.Host = "evil.example";
        Assert.Equal(HttpStatusCode.Forbidden, c.Send(req2).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, c.GetAsync("/files/../../etc/passwd").Result.StatusCode);
    }

    [Test]
    public static void InboxRunConfirmAndFinish()
    {
        var api = new Api { LlmFactory = _ => new FakeTeacherLlm() };
        using var srv = api.Start(0);
        using var c = Client(api);
        var lay = Settings.Load().Layout();
        Directory.CreateDirectory(Path.Combine(lay.Inbox, "病毒"));
        File.WriteAllText(Path.Combine(lay.Inbox, "病毒", "任务.md"), "七年级生物《病毒》，20 分钟");
        var run = J.Parse(c.PostAsync("/api/run-task", new StringContent("""{"id":"nightly"}""", Encoding.UTF8, "application/json")).Result.Content.ReadAsStringAsync().Result)!;
        Assert.True(run.Bool("ok"), J.Dump(run));
        api.WaitForRun();
        var tasks = J.Parse(c.GetStringAsync("/api/tasks").Result)!;
        var item = tasks.ArrOf("items").First(i => i.Str("name") == "病毒");
        Assert.Equal(ItemStatus.OutlineReady, item.Str("status"));
        Assert.True(File.Exists(Path.Combine(lay.Review, "病毒", "大纲.md")), "outline written");
        // confirm in chat → deck built, lesson finished
        var body = J.Dump(new JsonObject { ["session_id"] = item.Str("session_id"), ["text"] = "大纲没问题，请开始生成课件。" });
        c.PostAsync("/api/chat", new StringContent(body, Encoding.UTF8, "application/json")).Result.Content.ReadAsStringAsync().Wait();
        var after = new TaskStore(lay).Get("病毒");
        Assert.Equal(ItemStatus.Done, after.Str("status"));
        Assert.True(File.Exists(Path.Combine(lay.Done, "病毒", "备课报告.md")), "report");
        Assert.True(File.Exists(Path.Combine(lay.Done, "病毒", "资料", "任务.md")), "materials moved");
        Assert.True(!Directory.Exists(Path.Combine(lay.Review, "病毒")), "review cleaned");
    }
}

public static class RunnerTests
{
    [Test]
    public static void ConfirmedTonightIsGenerated()
    {
        var s = Settings.Load();
        var lay = s.Layout();
        File.WriteAllText(Path.Combine(lay.Inbox, "2026-12-15 病毒.txt"), "七年级生物《病毒》");
        var rec = Runner.RunTask("nightly", s, () => new FakeTeacherLlm());
        Assert.Equal("ok", rec.Str("result"));
        Assert.Equal(1, rec.ArrOf("outlined").Count);
        new TaskStore(lay).Set("2026-12-15 病毒.txt", ("status", ItemStatus.Confirmed));
        var rec2 = Runner.RunTask("nightly", s, () => new FakeTeacherLlm());
        Assert.Equal(1, rec2.ArrOf("generated").Count, J.Dump(rec2));
        Assert.True(File.Exists(Path.Combine(lay.Done, "病毒", "资料", "2026-12-15 病毒.txt")), "single-file item moved");
        Assert.True(Runner.LastRuns(s).Count == 2, "run records");
    }

    [Test]
    public static void MissingInfoGoesToReview()
    {
        var s = Settings.Load();
        var lay = s.Layout();
        Directory.CreateDirectory(Path.Combine(lay.Inbox, "lesson-x"));
        var llm = new ScriptedLlm((m, t) => m.Any(x => x.Str("role") == "tool")
            ? ScriptedLlm.Say("Waiting for the teacher.")
            : ScriptedLlm.ToolCall("request_info", new JsonObject { ["questions"] = J.Strs(["哪个年级？", "多长时间？"]) }));
        Runner.RunTask("nightly", s, () => llm);
        var it = new TaskStore(lay).Get("lesson-x");
        Assert.Equal(ItemStatus.NeedsInfo, it.Str("status"));
        Assert.Contains("哪个年级？", File.ReadAllText(Path.Combine(lay.Review, "lesson-x", "问题.md")));
    }

    [Test]
    public static void WeeklyPlanCreatesItems()
    {
        var s = Settings.Load();
        var lay = s.Layout();
        File.WriteAllText(Path.Combine(lay.Plan, "plan.txt"), "下周一：病毒");
        var llm = new ScriptedLlm((m, t) =>
        {
            var sys = m[0].Str("content");
            if (sys.Contains("WEEKLY PLANNING"))
                return m.Any(x => x.Str("role") == "tool") ? ScriptedLlm.Say("created")
                    : ScriptedLlm.ToolCall("create_inbox_item", new JsonObject { ["name"] = "2026-12-14 病毒", ["task"] = "七年级生物 病毒 20 分钟" });
            return m.Any(x => x.Str("role") == "tool") ? ScriptedLlm.Say("outline ready")
                : ScriptedLlm.ToolCall("set_outline", FakeTeacherLlm.Outline);
        });
        var rec = Runner.RunTask("weekly", s, () => llm);
        Assert.Equal("2026-12-14 病毒", rec.ArrOf("created")[0]!.GetValue<string>());
        Assert.Equal(1, rec.ArrOf("outlined").Count, J.Dump(rec));
    }

    [Test]
    public static void LockPreventsOverlap()
    {
        var s = Settings.Load();
        var lay = s.Layout();
        File.WriteAllText(Path.Combine(lay.Agent, "run.lock"), "1");
        Assert.Contains("skipped", Runner.RunTask("nightly", s, () => new FakeTeacherLlm()).Str("result"));
    }

    [Test]
    public static void ScheduleXml()
    {
        var x = Scheduler.BuildXml(new Schedule { Id = "weekly", Kind = "plan", Time = "7:05", Days = "SUN,WED" });
        Assert.Contains("<StartBoundary>2026-01-01T07:05:00</StartBoundary>", x);
        Assert.Contains("<Sunday /><Wednesday />", x);
        Assert.Contains("<StartWhenAvailable>true</StartWhenAvailable>", x);
        Assert.Contains("--run-task weekly", x);
        System.Xml.Linq.XDocument.Parse(x.Replace("encoding=\"UTF-16\"", ""));
    }

    [Test]
    public static void FolderNamesFollowLanguageOnce()
    {
        var root = Path.Combine(Program.Tmp, "en-ws");
        var en = Layout.Ensure(root, "en");
        Assert.Equal("Inbox", Path.GetFileName(en.Inbox));
        var again = Layout.Ensure(root, "zh");
        Assert.Equal("Inbox", Path.GetFileName(again.Inbox));
    }
}

public static class SkillTests
{
    static (string src, Ctx ctx) Demo()
    {
        var src = Path.Combine(Program.Tmp, "repo", "skills", "demo-skill");
        Directory.CreateDirectory(Path.Combine(src, "scripts"));
        File.WriteAllText(Path.Combine(src, "SKILL.md"), "---\nname: demo-skill\ndescription: >\n  A tiny test skill.\n---\n# Demo\nRun `${SKILL_DIR}/scripts/hello.py`.\n");
        File.WriteAllText(Path.Combine(src, "scripts", "hello.py"), "import sys, pathlib\npathlib.Path('made.txt').write_text('hi')\nprint('hello', *sys.argv[1:])\n");
        var ws = Settings.Load().Ws();
        var ctx = new Ctx
        {
            Workspace = ws, Session = new Session(Path.Combine(Program.Tmp, "s")), Memory = new Memory(Path.Combine(Program.Tmp, "m.json")), Engine = "demo-skill",
        };
        return (src, ctx);
    }

    [Test]
    public static void InstallFromFolderAndRun()
    {
        var (src, ctx) = Demo();
        SkillManager.ExtractFromFolder(src, "demo-skill");
        Assert.True(SkillManager.Status("demo-skill").Bool("ready"), "ready without requirements");
        Assert.Equal("A tiny test skill.", SkillManager.ListInstalled()[0].Str("description"));
        var r = ToolBox.Dispatch("use_skill", new JsonObject { ["name"] = "demo-skill" }, ctx);
        Assert.Contains(SkillManager.SkillDir("demo-skill").Replace('\\', '/') + "/scripts/hello.py", r.Str("skill_md"));
        if (SkillManager.FindPython() == null) return; // no Python on this machine: skip the run part
        var run = ToolBox.Dispatch("run_skill_script", new JsonObject { ["script"] = "scripts/hello.py", ["args"] = J.Strs(["world"]) }, ctx);
        Assert.Equal(0, (int)(run.Dbl("exit_code") ?? -1), J.Dump(run));
        Assert.Contains("hello world", run.Str("output"));
        Assert.True(File.Exists(Path.Combine(ctx.Projects, "made.txt")), "ran inside projects/");
    }

    [Test]
    public static void InstallFromRepoZip()
    {
        var (src, _) = Demo();
        var zip = Path.Combine(Program.Tmp, "repo.zip");
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
            foreach (var f in Directory.EnumerateFiles(Path.Combine(Program.Tmp, "repo"), "*", SearchOption.AllDirectories))
                z.CreateEntryFromFile(f, "ppt-main/" + Path.GetRelativePath(Path.Combine(Program.Tmp, "repo"), f).Replace('\\', '/'));
        SkillManager.ExtractSkill(zip, "demo-skill");
        Assert.True(File.Exists(Path.Combine(SkillManager.SkillDir("demo-skill"), "scripts", "hello.py")), "extracted");
    }

    [Test]
    public static void Sandbox()
    {
        var (src, ctx) = Demo();
        SkillManager.ExtractFromFolder(src, "demo-skill");
        ToolBox.Dispatch("use_skill", new JsonObject { ["name"] = "demo-skill" }, ctx);
        Assert.True(ToolBox.Dispatch("write_file", new JsonObject { ["path"] = "../outside.txt", ["content"] = "x" }, ctx).ContainsKey("error"), "write escape");
        Assert.True(ToolBox.Dispatch("run_skill_script", new JsonObject { ["script"] = "../../../etc/hosts" }, ctx).ContainsKey("error"), "script escape");
        Assert.True(ToolBox.Dispatch("read_file", new JsonObject { ["path"] = "/etc/hosts" }, ctx).ContainsKey("error"), "read escape");
        Assert.True(ToolBox.Dispatch("write_file", new JsonObject { ["path"] = "p1/spec.md", ["content"] = "ok" }, ctx).Bool("ok"), "write inside");
    }

    [Test]
    public static void SkillToolsHiddenWithoutEngine()
    {
        var ctx = new Ctx { Workspace = Settings.Load().Ws(), Session = new Session(Program.Tmp), Memory = new Memory(Path.Combine(Program.Tmp, "m.json")), Mode = "generate" };
        var names = ToolBox.SchemasFor(ctx).Select(s => s.ObjOf("function").Str("name")).ToHashSet();
        Assert.True(!names.Contains("run_skill_script") && names.Contains("render_deck"), string.Join(",", names));
    }
}
