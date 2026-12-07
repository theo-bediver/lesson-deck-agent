using System.Text.Json.Nodes;

namespace LessonDeck;

/// <summary>
/// Teacher memory: durable habits and preferences kept across sessions and injected into the prompt.
/// Only things the teacher actually said that will still hold next time; never one-off task details or the model's guesses.
/// The teacher can see and delete every item in the app.
/// </summary>
public class Memory
{
    public static readonly string[] Categories = ["profile", "style", "template", "teaching", "correction"];

    static readonly Dictionary<string, string> CategoryDesc = new()
    {
        ["profile"] = "background (subject, grade, school type)",
        ["style"] = "slide style preferences",
        ["template"] = "preferred templates",
        ["teaching"] = "teaching habits",
        ["correction"] = "corrections to avoid repeating",
    };

    public static JsonObject CategoryLabels(string lang)
    {
        var o = new JsonObject();
        foreach (var c in Categories) o[c] = I18n.T("cat_" + c, lang);
        return o;
    }

    readonly string _path;
    static readonly object Gate = new();
    public JsonArray Items { get; private set; } = [];

    public Memory(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path)) Items = J.Parse(File.ReadAllText(path)).ArrOf("items").DeepClone().AsArray();
        }
        catch (IOException) { }
    }

    public void Save()
    {
        lock (Gate) File.WriteAllText(_path, J.Dump(new JsonObject { ["items"] = Items.DeepClone() }, true));
    }

    public JsonObject Add(string text, string category = "teaching", string source = "agent")
    {
        text = text.Trim();
        if (text == "") throw new ArgumentException("memory text is empty");
        if (!Categories.Contains(category)) category = "teaching";
        var today = DateTime.Now.ToString("yyyy-MM-dd");
        foreach (var it in Items.OfType<JsonObject>()) // de-duplicate: same category and one text contains the other
        {
            var old = it.Str("text");
            if (it.Str("category") == category && (text.Contains(old) || old.Contains(text)))
            {
                it["text"] = text.Length >= old.Length ? text : old;
                it["updated"] = today;
                Save();
                return it;
            }
        }
        var item = new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString("N")[..8], ["text"] = text, ["category"] = category, ["source"] = source, ["updated"] = today,
        };
        Items.Add(item);
        Save();
        return item;
    }

    public bool Remove(string id)
    {
        var hit = Items.OfType<JsonObject>().FirstOrDefault(i => i.Str("id") == id);
        if (hit == null) return false;
        Items.Remove(hit);
        Save();
        return true;
    }

    public string AsPrompt()
    {
        if (Items.Count == 0) return "(Nothing remembered about this teacher yet.)";
        var lines = new List<string>();
        foreach (var cat in Categories)
        {
            var rows = Items.OfType<JsonObject>().Where(i => i.Str("category") == cat).ToList();
            if (rows.Count == 0) continue;
            lines.Add($"[{CategoryDesc[cat]}]");
            lines.AddRange(rows.Select(i => $"- ({i.Str("id")}) {i.Str("text")}"));
        }
        return string.Join("\n", lines);
    }

    public const string ReflectPrompt = """
        You maintain a teacher's memory for a lesson-planning assistant. Below is the latest exchange.
        Extract only durable facts the teacher stated themselves that will matter for future lessons:
        subject and grade, preferred slide style, preferred templates, teaching habits, corrections ("don't do X again").
        Do NOT record: this lesson's specific content, one-off requests, your own guesses, or anything already in memory.
        Write each item in the teacher's own language.
        Output JSON only: {"items":[{"text":"...","category":"profile|style|template|teaching|correction"}]}, or {"items":[]} if none.

        Existing memory:
        {memory}

        Latest exchange:
        {dialog}
        """;

    /// <summary>Pull the JSON object out of the model output, tolerating extra text.</summary>
    public static List<(string text, string category)> ParseReflection(string text)
    {
        var outp = new List<(string, string)>();
        int s = text.IndexOf('{'), e = text.LastIndexOf('}');
        if (s < 0 || e < s) return outp;
        var data = J.Parse(text[s..(e + 1)]);
        foreach (var it in data.ArrOf("items"))
        {
            var t = it.Str("text").Trim();
            if (it is JsonObject && t != "")
                outp.Add((t.Length > 200 ? t[..200] : t, it.Has("category") ? it.Str("category") : "teaching"));
        }
        return outp.Take(5).ToList();
    }
}
