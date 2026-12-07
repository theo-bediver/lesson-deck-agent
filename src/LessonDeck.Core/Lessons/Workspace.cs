using System.Text.Json.Nodes;

namespace LessonDeck.Lessons;

/// <summary>
/// The fixed lesson folder:
///   待备课 | Inbox      one sub-folder (or single file) per lesson to prepare
///   模板 | Templates    default.pptx = the teacher's usual template
///   教学计划 | Plan       optional weekly plan / timetable
///   已完成 | Done       one folder per finished lesson
///   待确认 | Review     lessons waiting for the teacher (outline to confirm, questions to answer)
///   uploads            files attached in chat
///   .agent/            task state, run logs, lock
/// Folder names are chosen in the UI language when the folder is first created, then kept.
/// </summary>
public sealed record Layout(string Root, string Inbox, string Templates, string Plan, string Done, string Review, string Uploads, string Agent)
{
    public static readonly Dictionary<string, (string zh, string en)> Names = new()
    {
        ["inbox"] = ("待备课", "Inbox"),
        ["templates"] = ("模板", "Templates"),
        ["plan"] = ("教学计划", "Plan"),
        ["done"] = ("已完成", "Done"),
        ["review"] = ("待确认", "Review"),
    };

    public static Layout Ensure(string root, string lang = "zh")
    {
        Directory.CreateDirectory(root);
        var agent = Path.Combine(root, ".agent");
        Directory.CreateDirectory(agent);
        try { File.SetAttributes(agent, File.GetAttributes(agent) | FileAttributes.Hidden); } catch (Exception) { }
        var namesFile = Path.Combine(agent, "folders.json");
        var names = new Dictionary<string, string>();
        if (File.Exists(namesFile) && J.Parse(File.ReadAllText(namesFile)) is JsonObject saved)
            foreach (var k in Names.Keys) names[k] = saved.Str(k);
        if (Names.Keys.Any(k => !names.ContainsKey(k) || names[k] == ""))
        {
            foreach (var (k, pair) in Names)
            {
                names[k] = lang == "en" ? pair.en : pair.zh;
                if (Directory.Exists(Path.Combine(root, pair.zh))) names[k] = pair.zh; // keep folders that already exist
                else if (Directory.Exists(Path.Combine(root, pair.en))) names[k] = pair.en;
            }
            var o = new JsonObject();
            foreach (var (k, v) in names) o[k] = v;
            File.WriteAllText(namesFile, J.Dump(o));
        }
        string P(string k) { var p = Path.Combine(root, names[k]); Directory.CreateDirectory(p); return p; }
        var lay = new Layout(root, P("inbox"), P("templates"), P("plan"), P("done"), P("review"), Path.Combine(root, "uploads"), agent);
        Directory.CreateDirectory(lay.Uploads);
        Directory.CreateDirectory(Path.Combine(agent, "runs"));
        return lay;
    }

    public string Rel(string p) => Path.GetRelativePath(Root, p).Replace('\\', '/');

    public string Folder(string key) => key switch
    {
        "inbox" => Inbox, "templates" => Templates, "plan" => Plan, "done" => Done, "review" => Review, _ => Root,
    };

    public string? DefaultTemplate()
    {
        foreach (var n in new[] { "default.pptx", "默认模板.pptx" })
            if (File.Exists(Path.Combine(Templates, n))) return Path.Combine(Templates, n);
        var all = Directory.GetFiles(Templates, "*.pptx").Where(f => !Path.GetFileName(f).StartsWith("~$")).ToList();
        return all.Count == 1 ? all[0] : null;
    }
}

public static class ItemStatus
{
    public const string New = "new", OutlineReady = "outline_ready", NeedsInfo = "needs_info", Confirmed = "confirmed",
        Generating = "generating", Done = "done", Failed = "failed";
}

/// <summary>State of inbox items, kept in .agent/tasks.json.</summary>
public sealed class TaskStore
{
    static readonly object Gate = new();
    readonly Layout _layout;
    readonly string _path;
    public JsonObject Items { get; private set; } = new();

    public TaskStore(Layout layout)
    {
        _layout = layout;
        _path = Path.Combine(layout.Agent, "tasks.json");
        lock (Gate)
        {
            try { if (File.Exists(_path)) Items = J.Parse(File.ReadAllText(_path)) as JsonObject ?? new JsonObject(); }
            catch (IOException) { }
        }
    }

    public void Save()
    {
        lock (Gate)
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, J.Dump(Items, true));
            File.Move(tmp, _path, true);
        }
    }

    public JsonObject Get(string name)
    {
        if (Items[name] is JsonObject o) return o;
        var n = new JsonObject { ["status"] = ItemStatus.New, ["session_id"] = "", ["message"] = "", ["outputs"] = new JsonArray() };
        Items[name] = n;
        return n;
    }

    public JsonObject Set(string name, params (string k, JsonNode? v)[] kv)
    {
        var it = Get(name);
        foreach (var (k, v) in kv) it[k] = v;
        it["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
        Save();
        return it;
    }

    public string? BySession(string sid) => Items.FirstOrDefault(kv => kv.Value.Str("session_id") == sid).Key;

    /// <summary>Register new inbox entries; return names of all entries currently in the inbox.</summary>
    public List<string> ScanInbox()
    {
        var names = Directory.EnumerateFileSystemEntries(_layout.Inbox).Select(Path.GetFileName)
            .Where(n => n != null && !n.StartsWith('.') && !n.StartsWith("~$") && n != "desktop.ini" && n != "Thumbs.db")
            .Select(n => n!).Order(StringComparer.Ordinal).ToList();
        foreach (var n in names) Get(n);
        Save();
        return names;
    }

    public JsonArray Listing()
    {
        var order = new Dictionary<string, int>
        {
            [ItemStatus.OutlineReady] = 0, [ItemStatus.NeedsInfo] = 1, [ItemStatus.Confirmed] = 2, [ItemStatus.Generating] = 3,
            [ItemStatus.New] = 4, [ItemStatus.Failed] = 5, [ItemStatus.Done] = 6,
        };
        var rows = Items.Select(kv =>
        {
            var o = (JsonObject)kv.Value!.DeepClone();
            o["name"] = kv.Key;
            return o;
        }).OrderBy(o => order.GetValueOrDefault(o.Str("status"), 9)).ThenBy(o => o.Str("updated"));
        return J.Arr(rows);
    }
}

public static class Items
{
    public static List<string> Files(Layout layout, string name)
    {
        var p = Path.Combine(layout.Inbox, name);
        if (File.Exists(p)) return [p];
        if (!Directory.Exists(p)) return [];
        return Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories)
            .Where(x => !Path.GetFileName(x).StartsWith("~$") && !Path.GetFileName(x).StartsWith('.')).Order(StringComparer.Ordinal).ToList();
    }

    public static string ReadTaskNotes(Layout layout, string name)
    {
        var p = Path.Combine(layout.Inbox, name);
        if (!Directory.Exists(p)) return "";
        foreach (var n in new[] { "task.md", "任务.md", "task.txt", "任务.txt" })
        {
            var f = Path.Combine(p, n);
            if (File.Exists(f))
            {
                var t = Render.Documents.ReadText(f);
                return t.Length > 3000 ? t[..3000] : t;
            }
        }
        return "";
    }

    public static string Unique(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        for (int k = 2; ; k++)
        {
            var c = Path.Combine(dir, $"{stem}-{k}{ext}");
            if (!File.Exists(c) && !Directory.Exists(c)) return c;
        }
    }

    public static string OutlineMarkdown(JsonObject deck, string lang)
    {
        var meta = deck.ObjOf("meta");
        var slides = deck.ArrOf("slides");
        bool zh = lang != "en";
        var lines = new List<string> { $"# {meta.Str("title")} — {(zh ? "课件大纲（待确认）" : "Outline (to confirm)")}", "" };
        var mins = meta.Dbl("total_minutes") ?? 0;
        var info = string.Join(" · ", new[] { meta.Str("subject"), meta.Str("grade"), mins > 0 ? $"{J.Num(mins)} {(zh ? "分钟" : "min")}" : "" }.Where(x => x != ""));
        if (info != "") lines.AddRange([info, ""]);
        if (meta.Has("storyline")) lines.AddRange([(zh ? "**讲课主线：**" : "**Storyline:** ") + meta.Str("storyline"), ""]);
        int i = 0;
        foreach (var s in slides)
        {
            i++;
            var goal = s.Has("goal") ? " — " + s.Str("goal") : "";
            lines.Add($"{i}. [{s.Str("type")}] {s.Str("title")}{goal}");
        }
        lines.AddRange(["", zh ? "确认方法：在备课助手里打开这节课，点“确认”；或直接告诉助手要改哪里。"
            : "To confirm: open this lesson in Lesson Deck Agent and click Confirm, or tell the assistant what to change."]);
        return string.Join("\n", lines) + "\n";
    }

    public static string ReportMarkdown(JsonObject deck, List<string> files, List<string> issues, long usage, string lang)
    {
        var meta = deck.ObjOf("meta");
        var slides = deck.ArrOf("slides");
        bool zh = lang != "en";
        var total = slides.Sum(s => s.Dbl("minutes") ?? 0);
        var lines = new List<string>
        {
            $"# {meta.Str("title")} — {(zh ? "备课报告" : "Lesson report")}", "",
            zh ? $"共 {slides.Count} 页，约 {J.Num(total)} 分钟。" : $"{slides.Count} slides, about {J.Num(total)} minutes.", "",
        };
        if (meta.Has("storyline")) lines.AddRange([(zh ? "**讲课主线：**" : "**Storyline:** ") + meta.Str("storyline"), ""]);
        lines.Add("## " + (zh ? "文件" : "Files"));
        lines.AddRange(files.Select(f => "- " + f));
        lines.AddRange(["", "## " + (zh ? "自检发现的问题" : "Issues found by the self-check")]);
        lines.AddRange(issues.Count > 0 ? issues.Select(x => "- " + x) : ["- " + (zh ? "无" : "None")]);
        lines.AddRange(["", "## " + (zh ? "请老师核实" : "Please verify"),
            "- " + (zh ? "课件中的事实、数据、名称和题目答案；生成内容是草稿，需要老师把关。" : "Facts, figures, names and quiz answers; the deck is a draft for the teacher to check.")]);
        lines.AddRange(["", (zh ? "本次用量：约 " : "Usage: about ") + usage.ToString("N0") + " tokens"]);
        return string.Join("\n", lines) + "\n";
    }

    public static void MoveToDone(Layout layout, string name, string destFolder, string lang)
    {
        var src = Path.Combine(layout.Inbox, name);
        var target = Unique(Path.Combine(destFolder, lang != "en" ? "资料" : "Materials"));
        Directory.CreateDirectory(destFolder);
        if (Directory.Exists(src)) Directory.Move(src, target);
        else if (File.Exists(src)) { Directory.CreateDirectory(target); File.Move(src, Path.Combine(target, name)); }
    }
}
