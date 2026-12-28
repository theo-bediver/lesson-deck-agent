using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using LessonDeck.Lessons;
using LessonDeck.Skills;
using LessonDeck.Tools;

namespace LessonDeck.Server;

/// <summary>Native features the desktop shell provides (file pickers). Null in the browser and in tests.</summary>
public interface INativeHost
{
    List<string> PickFiles();
    string PickFolder();
    string PickZip();
}

/// <summary>Backend for the app UI: the same endpoints the page calls with fetch().</summary>
public sealed class Api
{
    public static string Version => typeof(Api).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";

    readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    Task? _runTask;
    public INativeHost? Native { get; set; }
    public Func<Settings, ILlm>? LlmFactory { get; set; }
    /// <summary>MCP servers for chat (tests set this; the app uses mcp.json from the data folder).</summary>
    public global::LessonDeck.Mcp.McpHub? McpHub { get; set; }
    public int Port { get; set; }
    public HttpServer? Server { get; private set; }

    public HttpServer Start(int preferredPort = 8765)
    {
        Server = new HttpServer(Handle, preferredPort) { Log = Log.Write };
        Port = Server.Port;
        Server.Start();
        return Server;
    }

    static Settings S() => Settings.Load();
    static Memory Mem() => new(Path.Combine(Settings.DataDir(), "memory.json"));
    static string SessionsDir() => Path.Combine(Settings.DataDir(), "sessions");

    ILlm MakeLlm(Settings s)
    {
        if (LlmFactory != null) return LlmFactory(s);
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LESSON_AGENT_FAKE"))) return new FakeTeacherLlm(); // demo / test mode
        return new LlmClient(s);
    }

    public static string IndexHtml()
    {
        using var st = typeof(Api).Assembly.GetManifestResourceStream("web/index.html") ?? throw new FileNotFoundException("web/index.html");
        using var rd = new StreamReader(st, Encoding.UTF8);
        return rd.ReadToEnd();
    }

    /// <summary>Requests must come from our own page: blocks other websites (CSRF) and DNS-rebinding tricks.</summary>
    bool Trusted(Request r)
    {
        var host = r.Headers.GetValueOrDefault("Host", "");
        if (host != $"127.0.0.1:{Port}" && host != $"localhost:{Port}") return false;
        if (r.Method == "GET") return true;
        var origin = r.Headers.GetValueOrDefault("Origin", "");
        return origin == "" || origin == $"http://127.0.0.1:{Port}" || origin == $"http://localhost:{Port}";
    }

    public Response Handle(Request r)
    {
        if (!Trusted(r)) return Response.Text("forbidden", 403);
        var path = r.Path;
        var m = r.Method;
        if (m == "GET" && path == "/") return Response.Html(IndexHtml());
        if (m == "GET" && path == "/api/state") return Response.Json(State());
        if (m == "POST" && path == "/api/settings") return Response.Json(SaveSettings(r.Json()));
        if (m == "POST" && path == "/api/test") return Response.Json(TestConnection());
        if (m == "POST" && path == "/api/language") return Response.Json(SetLanguage(r.Json()));
        if (m == "POST" && path == "/api/session/new")
        {
            var sess = new Session(SessionsDir());
            sess.Save();
            return Response.Json(new JsonObject { ["id"] = sess.Id });
        }
        if (m == "GET" && path.StartsWith("/api/session/"))
        {
            var sid = path["/api/session/".Length..];
            if (!Session.ValidId(sid)) throw new HttpError(400, "bad id");
            var sess = new Session(SessionsDir(), sid);
            return Response.Json(new JsonObject
            {
                ["id"] = sess.Id, ["title"] = sess.Title, ["history"] = sess.VisibleHistory(), ["deck"] = sess.Deck.DeepClone(),
                ["outputs"] = J.Strs(sess.Outputs),
            });
        }
        if (m == "POST" && path == "/api/upload") return Response.Json(Upload(r));
        if (m == "POST" && path == "/api/chat") return Chat(r.Json());
        if (m == "POST" && path == "/api/memory")
        {
            var b = r.Json();
            return Response.Json(Mem().Add(b.Str("text"), b.Has("category") ? b.Str("category") : "teaching", "teacher").DeepClone());
        }
        if (m == "DELETE" && path.StartsWith("/api/memory/")) return Response.Json(new JsonObject { ["ok"] = Mem().Remove(path["/api/memory/".Length..]) });
        if (m == "GET" && path.StartsWith("/files/"))
        {
            var p = WsPath(path["/files/".Length..]);
            return Response.File(p, Path.GetFileName(p));
        }
        if (m == "POST" && path == "/api/open") return Response.Json(Open(r.Json()));
        if (m == "GET" && path == "/api/tasks") return Response.Json(Tasks());
        if (m == "POST" && path == "/api/schedules") return Response.Json(SaveSchedules(r.Json()));
        if (m == "POST" && path == "/api/run-task") return Response.Json(RunNow(r.Json()));
        if (m == "POST" && path == "/api/item") return Response.Json(ItemAction(r.Json()));
        if (m == "GET" && path == "/api/skills") return Response.Json(SkillsState());
        if (m == "POST" && path == "/api/skills/install")
        {
            var b = r.Json();
            if (!Regex.IsMatch(b.Str("name"), @"^[\w\-]+$")) throw new HttpError(400, "bad name");
            SkillManager.Install(b.Str("name"), b.Str("source").Trim());
            return Response.Json(new JsonObject { ["ok"] = true });
        }
        if (m == "POST" && path == "/api/engine") return Response.Json(SetEngine(r.Json()));
        if (m == "POST" && path.StartsWith("/api/native/")) return Response.Json(NativeCall(path["/api/native/".Length..]));
        return Response.Text("not found", 404);
    }

    // ---------------- state & settings ----------------
    JsonObject State()
    {
        var s = S();
        var presets = new JsonObject();
        foreach (var (k, v) in Settings.Presets)
            presets[k] = new JsonObject { ["label"] = v.Label, ["base_url"] = v.BaseUrl, ["model"] = v.Model, ["hint"] = v.Hint };
        return new JsonObject
        {
            ["version"] = Version, ["settings"] = s.Public(), ["presets"] = presets, ["sessions"] = Session.ListAll(SessionsDir()),
            ["memory"] = Mem().Items.DeepClone(), ["categories"] = Memory.CategoryLabels(s.UiLang()), ["desktop"] = Native != null,
        };
    }

    static JsonObject SaveSettings(JsonObject b)
    {
        var s = S();
        s.Provider = b.Str("provider");
        s.BaseUrl = b.Str("base_url").Trim();
        s.Model = b.Str("model").Trim();
        if (b.Str("api_key").Trim() != "") s.ApiKey = b.Str("api_key").Trim();
        if (b.Str("workspace").Trim() != "") s.Workspace = b.Str("workspace").Trim();
        if (b.Str("language") is "zh" or "en" or "auto") s.Language = b.Str("language");
        s.Save();
        s.Ws();
        return s.Public();
    }

    JsonObject TestConnection()
    {
        var s = S();
        try
        {
            var outp = MakeLlm(s).Chat(new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Reply with exactly: OK" }));
            var c = outp.Str("content");
            return new JsonObject { ["ok"] = true, ["reply"] = c.Length > 50 ? c[..50] : c };
        }
        catch (LlmException e) { return new JsonObject { ["ok"] = false, ["error"] = e.Message }; }
    }

    static JsonObject SetLanguage(JsonObject b)
    {
        var s = S();
        if (b.Str("language") is "zh" or "en" or "auto")
        {
            s.Language = b.Str("language");
            s.Save();
        }
        return new JsonObject { ["language"] = s.Language, ["categories"] = Memory.CategoryLabels(s.UiLang()) };
    }

    static string UniqueUpload(string dir, string name)
    {
        name = Path.GetFileName(name);
        if (name == "") name = "file";
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        var target = Path.Combine(dir, name);
        for (int k = 1; File.Exists(target); k++) target = Path.Combine(dir, $"{stem}({k}){ext}");
        return target;
    }

    static JsonObject Upload(Request r)
    {
        var up = Path.Combine(S().Ws(), "uploads");
        Directory.CreateDirectory(up);
        var saved = new JsonArray();
        foreach (var (_, filename, data) in r.Files())
        {
            var target = UniqueUpload(up, filename.Replace('\\', '/').Split('/').Last());
            File.WriteAllBytes(target, data);
            saved.Add(Path.GetFileName(target));
        }
        return new JsonObject { ["saved"] = saved };
    }

    public static List<string> CopyIntoUploads(IEnumerable<string> paths)
    {
        var up = Path.Combine(S().Ws(), "uploads");
        Directory.CreateDirectory(up);
        var saved = new List<string>();
        foreach (var p in paths)
        {
            var target = UniqueUpload(up, Path.GetFileName(p));
            File.Copy(p, target);
            saved.Add(Path.GetFileName(target));
        }
        return saved;
    }

    // ---------------- chat (server-sent events) ----------------
    Response Chat(JsonObject b)
    {
        var sid = b.Str("session_id");
        if (!Session.ValidId(sid)) throw new HttpError(400, "bad id");
        var gate = _locks.GetOrAdd(sid, _ => new SemaphoreSlim(1, 1));
        if (!gate.Wait(0)) throw new HttpError(409, "busy");
        var ch = Channel.CreateUnbounded<JsonObject>();
        void Emit(JsonObject e) => ch.Writer.TryWrite((JsonObject)e.DeepClone());
        var text = b.Str("text");
        var attachments = b.ArrOf("attachments").Select(J.AsStr).ToList();
        Task.Run(() =>
        {
            var s = S();
            try
            {
                var sess = new Session(SessionsDir(), sid);
                var mem = Mem();
                ILlm llm;
                try { llm = MakeLlm(s); }
                catch (LlmException e) { Emit(new JsonObject { ["type"] = "error", ["text"] = e.Message }); return; }
                var lay = s.Layout();
                var ctx = new Ctx { Workspace = lay.Root, Session = sess, Memory = mem, UiLang = s.UiLang(), DoneDir = lay.Done, Engine = ActiveEngine(s), Mcp = McpHub ?? global::LessonDeck.Mcp.McpHub.Shared };
                var store = new TaskStore(lay);
                var item = store.BySession(sess.Id);
                if (item != null) // this chat belongs to an inbox lesson: finish it when the deck is rendered
                {
                    ctx.Item = item;
                    ctx.OnRendered = (files, issues) => Runner.Finish(lay, store, item, sess, files, issues, llm.UsedTokens, s.UiLang());
                }
                new Agent(llm, sess, mem, ctx, Emit).Run(text, attachments);
                Emit(new JsonObject { ["type"] = "title", ["text"] = sess.Title });
            }
            catch (Exception e)
            {
                Log.Write("chat failed: " + e);
                Emit(new JsonObject { ["type"] = "error", ["text"] = I18n.T("err_program", s.UiLang()) + $"{e.GetType().Name}: {e.Message}" });
            }
            finally
            {
                Emit(new JsonObject { ["type"] = "done" });
                ch.Writer.TryComplete();
                gate.Release();
            }
        });
        return Response.Stream(async (stream, ct) =>
        {
            await foreach (var ev in ch.Reader.ReadAllAsync(ct))
            {
                var bytes = Encoding.UTF8.GetBytes("data: " + J.Dump(ev) + "\n\n");
                try
                {
                    await stream.WriteAsync(bytes, ct);
                    await stream.FlushAsync(ct);
                }
                catch (IOException) { } // the page went away; the agent keeps working and saves the session
            }
        });
    }

    // ---------------- files ----------------
    static string WsPath(string rel)
    {
        var ws = Path.GetFullPath(S().Ws());
        var p = Path.GetFullPath(Path.Combine(ws, rel));
        if (!Ctx.Under(p, ws) || (!File.Exists(p) && !Directory.Exists(p))) throw new HttpError(404, "not found");
        return p;
    }

    static JsonObject Open(JsonObject b)
    {
        var rel = b.Str("path");
        var p = rel == "" ? S().Ws() : WsPath(rel);
        bool folder = b.Bool("folder");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (folder && File.Exists(p)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{p}\"") { UseShellExecute = false });
                else Process.Start(new ProcessStartInfo(p) { UseShellExecute = true });
            }
            else if (OperatingSystem.IsMacOS()) Process.Start("open", folder && File.Exists(p) ? Path.GetDirectoryName(p)! : p);
            else Process.Start("xdg-open", folder && File.Exists(p) ? Path.GetDirectoryName(p)! : p);
        }
        catch (Exception e) { return new JsonObject { ["ok"] = false, ["error"] = e.Message }; }
        return new JsonObject { ["ok"] = true };
    }

    // ---------------- lessons inbox & scheduled tasks ----------------
    JsonObject Tasks()
    {
        var s = S();
        var lay = s.Layout();
        var store = new TaskStore(lay);
        store.ScanInbox();
        var scheds = new JsonArray();
        foreach (var sc in s.Schedules)
        {
            var o = new JsonObject { ["id"] = sc.Id, ["kind"] = sc.Kind, ["enabled"] = sc.Enabled, ["time"] = sc.Time, ["days"] = sc.Days };
            if (sc.Enabled) foreach (var (k, v) in Scheduler.Query(sc.Id)) o[k] = v?.DeepClone();
            scheds.Add(o);
        }
        var folders = new JsonObject();
        foreach (var k in Layout.Names.Keys) folders[k] = lay.Rel(lay.Folder(k));
        return new JsonObject
        {
            ["supported"] = Scheduler.Supported, ["schedules"] = scheds, ["budget"] = s.RunBudgetTokens, ["items"] = store.Listing(),
            ["runs"] = Runner.LastRuns(s, 5), ["running"] = (_runTask is { IsCompleted: false }) || RunLock.Active(Path.Combine(lay.Agent, "run.lock")),
            ["folders"] = folders,
        };
    }

    static JsonObject SaveSchedules(JsonObject b)
    {
        var s = S();
        var results = new JsonObject();
        foreach (var sc in b.ArrOf("schedules").OfType<JsonObject>())
        {
            var cur = s.Schedules.FirstOrDefault(x => x.Id == sc.Str("id"));
            if (cur == null) continue;
            cur.Enabled = sc.Bool("enabled");
            if (Regex.IsMatch(sc.Str("time"), @"^\d{1,2}:\d{2}$")) cur.Time = sc.Str("time");
            var days = sc.Str("days");
            if (days == "daily" || (days != "" && days.Split(',').All(Scheduler.Days.Contains))) cur.Days = days;
            results[cur.Id] = Scheduler.Register(cur);
        }
        var budget = b.Dbl("budget") ?? 0;
        if (budget > 0) s.RunBudgetTokens = (long)budget;
        s.Save();
        return new JsonObject { ["results"] = results };
    }

    JsonObject RunNow(JsonObject b)
    {
        if (_runTask is { IsCompleted: false }) throw new HttpError(409, "busy");
        var s = S();
        if (s.ApiKey == "" && LlmFactory == null && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("LESSON_AGENT_FAKE")))
            return new JsonObject { ["ok"] = false, ["error"] = I18n.T("err_no_key", s.UiLang()) };
        var id = b.Str("id");
        _runTask = Task.Run(() => Runner.RunTask(id, s, () => MakeLlm(s)));
        return new JsonObject { ["ok"] = true };
    }

    public void WaitForRun() => _runTask?.Wait();

    static JsonObject ItemAction(JsonObject b)
    {
        var store = new TaskStore(S().Layout());
        var name = b.Str("name");
        if (!store.Items.ContainsKey(name)) throw new HttpError(404, "no such lesson");
        switch (b.Str("action"))
        {
            case "confirm_tonight": store.Set(name, ("status", ItemStatus.Confirmed), ("notes", b.Str("notes"))); break;
            case "retry": store.Set(name, ("status", ItemStatus.New), ("tried_outline", false), ("message", "")); break;
            case "dismiss": store.Items.Remove(name); store.Save(); break;
            default: throw new HttpError(400, "bad action");
        }
        return new JsonObject { ["ok"] = true };
    }

    // ---------------- skills / design engine ----------------
    /// <summary>The configured design skill, if it is installed and ready; otherwise the built-in renderer.</summary>
    public static string ActiveEngine(Settings s) =>
        s.Engine != "" && s.Engine != "fast" && SkillManager.Status(s.Engine).Bool("ready") ? s.Engine : "";

    static JsonObject SkillsState()
    {
        var s = S();
        var known = new JsonArray();
        foreach (var (k, v) in SkillManager.Known)
        {
            var o = SkillManager.Status(k);
            o["label"] = v.Label; o["repo"] = v.Repo; o["license"] = v.License;
            known.Add(o);
        }
        return new JsonObject
        {
            ["engine"] = s.Engine, ["active"] = ActiveEngine(s), ["known"] = known,
            ["installed"] = J.Arr(SkillManager.ListInstalled().Select(x => (JsonNode?)x)),
        };
    }

    static JsonObject SetEngine(JsonObject b)
    {
        var s = S();
        var e = b.Str("engine");
        s.Engine = e == "fast" || SkillManager.Status(e).Bool("installed") ? e : "fast";
        s.Save();
        return new JsonObject { ["engine"] = s.Engine, ["active"] = ActiveEngine(s) };
    }

    // ---------------- native pickers (desktop only) ----------------
    JsonObject NativeCall(string what)
    {
        if (Native == null) throw new HttpError(404, "not available");
        return what switch
        {
            "pick-files" => new JsonObject { ["saved"] = J.Strs(Native.PickFiles()) },
            "pick-folder" => new JsonObject { ["path"] = Native.PickFolder() },
            "pick-zip" => new JsonObject { ["path"] = Native.PickZip() },
            _ => throw new HttpError(404, "unknown"),
        };
    }
}
