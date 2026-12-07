using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LessonDeck.Lessons;

namespace LessonDeck;

public record Preset(string Label, string BaseUrl, string Model, string Hint);

/// <summary>Settings and paths. All user data stays on this computer.</summary>
public class Settings
{
    public const string AppName = "LessonDeckAgent";

    // All providers use the OpenAI-compatible API, so switching only changes base_url and model.
    public static readonly Dictionary<string, Preset> Presets = new()
    {
        ["deepseek"] = new("DeepSeek", "https://api.deepseek.com", "deepseek-v4-pro",
            "deepseek-v4-pro (best) / deepseek-flash (cheaper)"),
        ["qwen"] = new("Qwen / 通义千问 (Alibaba Cloud Model Studio)", "https://dashscope.aliyuncs.com/compatible-mode/v1",
            "qwen3.7-plus", ""),
        ["custom"] = new("Custom (any OpenAI-compatible API)", "", "", ""),
    };

    public string Provider { get; set; } = "deepseek";
    public string BaseUrl { get; set; } = "https://api.deepseek.com";
    public string Model { get; set; } = "deepseek-v4-pro";
    public string ApiKey { get; set; } = "";
    public string Workspace { get; set; } = DefaultWorkspace();
    public double Temperature { get; set; } = 0.4;
    public string Language { get; set; } = "auto"; // UI language: auto / zh / en
    public long RunBudgetTokens { get; set; } = 2_000_000; // stop an unattended run after this many tokens
    public List<Schedule> Schedules { get; set; } =
    [
        new() { Id = "nightly", Kind = "inbox", Enabled = false, Time = "21:30", Days = "daily" },
        new() { Id = "weekly", Kind = "plan", Enabled = false, Time = "20:00", Days = "SUN" },
    ];
    public string Engine { get; set; } = "fast"; // fast = built-in renderer, or the name of an installed design skill

    /// <summary>Settings, memory, sessions and logs. On Windows: %APPDATA%\LessonDeckAgent.</summary>
    public static string DataDir()
    {
        var b = Environment.GetEnvironmentVariable("LESSON_AGENT_HOME");
        if (string.IsNullOrEmpty(b)) b = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(b)) b = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        var p = Path.Combine(b, AppName);
        Directory.CreateDirectory(p);
        return p;
    }

    /// <summary>A folder teachers can find easily: Documents\LessonDeckAgent.</summary>
    public static string DefaultWorkspace()
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrEmpty(docs) || !Directory.Exists(docs)) docs = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(docs, AppName);
    }

    static string FilePath => Path.Combine(DataDir(), "settings.json");

    public static Settings Load()
    {
        var s = new Settings();
        try
        {
            if (File.Exists(FilePath))
                s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath), J.Opts) ?? s;
        }
        catch (Exception e) when (e is JsonException or IOException) { }
        var env = Environment.GetEnvironmentVariable("LESSON_AGENT_API_KEY");
        if (!string.IsNullOrEmpty(env)) s.ApiKey = env; // handy for development
        if (s.Schedules.Count == 0) s.Schedules = new Settings().Schedules;
        return s;
    }

    public void Save()
    {
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, J.Pretty));
        File.Move(tmp, FilePath, true);
    }

    public string UiLang() => Language is "zh" or "en" ? Language : "zh";

    public JsonObject Public()
    {
        var d = (JsonObject)JsonSerializer.SerializeToNode(this, J.Opts)!;
        d["api_key"] = ApiKey.Length > 0 ? "…" + ApiKey[^Math.Min(4, ApiKey.Length)..] : "";
        d["has_key"] = ApiKey.Length > 0;
        return d;
    }

    /// <summary>The fixed lesson folder (created with its standard sub-folders).</summary>
    public Layout Layout()
    {
        var p = Workspace.Trim();
        if (p.StartsWith('~')) p = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + p[1..];
        if (!Path.IsPathRooted(p)) p = DefaultWorkspace();
        return Lessons.Layout.Ensure(p, UiLang());
    }

    public string Ws() => Layout().Root;
}

public class Schedule
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "inbox"; // inbox | plan
    public bool Enabled { get; set; }
    public string Time { get; set; } = "21:30";
    public string Days { get; set; } = "daily"; // daily or MON,TUE,…
}
