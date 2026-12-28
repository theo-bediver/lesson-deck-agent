using System.Text.Json.Nodes;

namespace LessonDeck.Tools;

/// <summary>Everything a tool may touch during one agent run.</summary>
public class Ctx
{
    public required string Workspace { get; init; }
    public required Session Session { get; init; }
    public required Memory Memory { get; init; }
    public Action<JsonObject> Emit { get; set; } = _ => { };
    public string UiLang { get; init; } = "zh";
    public string? DoneDir { get; init; }      // where finished decks go (default: <workspace>/output)
    public string Mode { get; init; } = "chat"; // chat | outline | generate | plan (the last three are unattended)
    public string Item { get; set; } = "";     // inbox item this session belongs to
    public Action<List<string>, List<string>>? OnRendered { get; set; }
    public Action<List<string>>? OnInfoNeeded { get; set; }
    public Func<string, string, string>? OnNewItem { get; set; }
    public string Engine { get; init; } = "";  // design skill to use instead of the built-in renderer
    public string ActiveSkill { get; set; } = "";
    public global::LessonDeck.Mcp.McpHub? Mcp { get; init; }      // tools from configured MCP servers (chat mode only)

    public string Uploads => Path.Combine(Workspace, "uploads");
    public string Projects => Path.Combine(Workspace, "projects");

    public static bool Under(string path, string root)
    {
        var p = Path.GetFullPath(path);
        var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return p.Equals(r, cmp) || p.StartsWith(r + Path.DirectorySeparatorChar, cmp);
    }

    /// <summary>Only files inside the lesson folder may be accessed. Bare file names fall back to uploads/.</summary>
    public string Resolve(string rel)
    {
        var p = Path.GetFullPath(Path.IsPathRooted(rel) ? rel : Path.Combine(Workspace, rel));
        if (!Under(p, Workspace)) throw new ToolError("Only files inside the lesson workspace can be read.");
        if (!File.Exists(p) && !Directory.Exists(p))
        {
            var cand = Path.Combine(Uploads, Path.GetFileName(rel));
            if (File.Exists(cand)) return cand;
            throw new ToolError($"File not found: {rel}. Call list_files to see what is available.");
        }
        return p;
    }

    /// <summary>Files the agent may read: the lesson folder and the active skill's folder.</summary>
    public string Readable(string path)
    {
        var p = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Workspace, path));
        var ok = Under(p, Workspace) || (ActiveSkill != "" && Under(p, Skills.SkillManager.SkillDir(ActiveSkill)));
        if (!ok) throw new ToolError("Only files in the lesson folder or the active skill can be read.");
        if (!File.Exists(p) && !Directory.Exists(p)) throw new ToolError($"Not found: {path}");
        return p;
    }

    public string Rel(string full) => Path.GetRelativePath(Workspace, full).Replace('\\', '/');
}

/// <summary>An error the model can fix: its message goes back as the tool result.</summary>
public class ToolError(string message) : Exception(message);
