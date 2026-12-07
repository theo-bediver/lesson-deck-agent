using System.Text.Json.Nodes;

namespace LessonDeck;

/// <summary>One lesson-planning session: conversation + the deck draft. Saved locally so it can be resumed.</summary>
public class Session
{
    public string Folder { get; }
    public string Id { get; }
    public JsonArray Messages { get; set; } = [];
    public JsonObject Deck { get; set; } = NewDeck();
    public List<string> Outputs { get; set; } = [];
    public string Title { get; set; } = "";
    readonly object _gate = new();

    public static JsonObject NewDeck() => new() { ["meta"] = new JsonObject(), ["slides"] = new JsonArray() };

    public Session(string folder, string? sid = null)
    {
        Folder = folder;
        Directory.CreateDirectory(folder);
        Id = sid ?? DateTime.Now.ToString("yyyyMMdd-HHmmss-") + Guid.NewGuid().ToString("N")[..4];
        if (sid != null && File.Exists(PathOf))
        {
            var d = J.Parse(File.ReadAllText(PathOf)) as JsonObject;
            if (d != null)
            {
                Messages = d["messages"] as JsonArray ?? [];
                Deck = d["deck"] as JsonObject ?? NewDeck();
                Outputs = d.ArrOf("outputs").Select(J.AsStr).ToList();
                Title = d.Str("title");
                d.Clear(); // detach children so they can be re-parented on save
            }
        }
    }

    public static bool ValidId(string sid) => System.Text.RegularExpressions.Regex.IsMatch(sid, @"^[\w\-]+$");

    public string PathOf => Path.Combine(Folder, Id + ".json");

    public JsonArray Slides => Deck["slides"] as JsonArray ?? (JsonArray)(Deck["slides"] = new JsonArray());
    public JsonObject Meta => Deck["meta"] as JsonObject ?? (JsonObject)(Deck["meta"] = new JsonObject());

    public void Save()
    {
        lock (_gate)
        {
            var d = new JsonObject
            {
                ["id"] = Id, ["title"] = Title, ["messages"] = Messages.DeepClone(), ["deck"] = Deck.DeepClone(),
                ["outputs"] = J.Strs(Outputs), ["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
            };
            var tmp = PathOf + ".tmp";
            File.WriteAllText(tmp, J.Dump(d));
            File.Move(tmp, PathOf, true);
        }
    }

    /// <summary>Conversation for the UI (tool details hidden).</summary>
    public JsonArray VisibleHistory()
    {
        var out_ = new JsonArray();
        foreach (var m in Messages)
        {
            var role = m.Str("role");
            if (role == "user") out_.Add(new JsonObject { ["role"] = "user", ["text"] = m.Has("display") ? m.Str("display") : m.Str("content") });
            else if (role == "assistant" && m.Str("content") != "") out_.Add(new JsonObject { ["role"] = "assistant", ["text"] = m.Str("content") });
        }
        return out_;
    }

    public static JsonArray ListAll(string folder)
    {
        var rows = new JsonArray();
        if (!Directory.Exists(folder)) return rows;
        foreach (var p in Directory.GetFiles(folder, "*.json").OrderByDescending(x => x, StringComparer.Ordinal))
        {
            try
            {
                var d = J.Parse(File.ReadAllText(p));
                if (d == null || d.Str("id") == "") continue;
                rows.Add(new JsonObject { ["id"] = d.Str("id"), ["title"] = d.Str("title"), ["updated"] = d.Str("updated") });
            }
            catch (IOException) { }
        }
        return rows;
    }
}
