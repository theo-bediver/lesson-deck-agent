using System.Text.Json.Nodes;
using LessonDeck.Lessons;
using System.Text.RegularExpressions;

namespace LessonDeck.Mcp;

/// <summary>
/// The MCP servers the teacher (or a developer) has configured, with their tools exposed to the agent.
/// Config file: mcp.json in the data folder (%APPDATA%\LessonDeckAgent), in Claude Desktop's format:
///   { "mcpServers": { "everything": { "command": "npx", "args": ["-y", "@modelcontextprotocol/server-everything"] } } }
/// Each MCP tool becomes an agent tool named mcp__&lt;server&gt;__&lt;tool&gt;, so it sits next to the built-in tools
/// and the agent loop does not need to know where a tool lives.
/// Servers start on first use, not when the app opens.
/// </summary>
public sealed class McpHub : IDisposable
{
    public const string Prefix = "mcp__";

    record Entry(string Server, string Tool, JsonObject Schema);

    readonly Dictionary<string, McpServerConfig> _configs;
    readonly Dictionary<string, McpClient> _clients = new();
    readonly Dictionary<string, string> _errors = new();
    readonly Dictionary<string, Entry> _tools = new(); // agent tool name -> server + MCP tool name
    readonly object _lock = new();
    bool _connected;

    public McpHub(Dictionary<string, McpServerConfig> configs) => _configs = configs;

    public static string ConfigPath => Path.Combine(Settings.DataDir(), "mcp.json");

    /// <summary>Servers from mcp.json, or null when there is no config (MCP is then simply off).</summary>
    public static McpHub? Load(string? path = null)
    {
        path ??= ConfigPath;
        if (!File.Exists(path)) return null;
        var cfg = Parse(File.ReadAllText(path));
        return cfg.Count == 0 ? null : new McpHub(cfg);
    }

    public static Dictionary<string, McpServerConfig> Parse(string json)
    {
        var res = new Dictionary<string, McpServerConfig>();
        if (J.Parse(json) is not JsonObject root) throw new McpException("mcp.json is not valid JSON.");
        foreach (var (name, node) in root.ObjOf("mcpServers"))
        {
            if (node is not JsonObject o || o.Bool("disabled")) continue;
            var c = new McpServerConfig { Command = o.Str("command") };
            c.Args.AddRange(o.ArrOf("args").Select(J.AsStr));
            foreach (var (k, v) in o.ObjOf("env")) c.Env[k] = J.AsStr(v);
            res[name] = c;
        }
        return res;
    }

    static readonly Lazy<McpHub?> Default = new(() =>
    {
        try { return Load(); }
        catch (Exception e) { Log.Write("mcp config: " + e.Message); return null; }
    });

    /// <summary>The app-wide hub (one set of server processes per app run).</summary>
    public static McpHub? Shared => Default.Value;

    /// <summary>Agent tool name for an MCP tool. Model APIs allow [a-zA-Z0-9_-], at most 64 characters.</summary>
    public static string ToolName(string server, string tool)
    {
        static string Clean(string s) => Regex.Replace(s, "[^a-zA-Z0-9_-]", "_");
        var n = Prefix + Clean(server) + "__" + Clean(tool);
        return n.Length <= 64 ? n : n[..64];
    }

    /// <summary>Start every server, initialize it and list its tools. Safe to call many times.</summary>
    public void Connect()
    {
        lock (_lock)
        {
            if (_connected) return;
            _connected = true;
            foreach (var (name, cfg) in _configs)
            {
                McpClient? c = null;
                try
                {
                    c = McpClient.Start(name, cfg);
                    c.Initialize();
                    foreach (var t in c.ListTools())
                    {
                        var key = ToolName(name, t.Str("name"));
                        var schema = t["inputSchema"] as JsonObject ?? new JsonObject { ["type"] = "object" };
                        var parameters = (JsonObject)schema.DeepClone();
                        if (!parameters.ContainsKey("properties")) parameters["properties"] = new JsonObject();
                        _tools[key] = new Entry(name, t.Str("name"), new JsonObject
                        {
                            ["type"] = "function",
                            ["function"] = new JsonObject
                            {
                                ["name"] = key,
                                ["description"] = $"[MCP server '{name}'] " + t.Str("description"),
                                ["parameters"] = parameters,
                            },
                        });
                    }
                    _clients[name] = c;
                    Log.Write($"mcp {name}: {c.ServerInfo.Str("name")} {c.ServerInfo.Str("version")}, {_tools.Values.Count(e => e.Server == name)} tools");
                }
                catch (McpException e)
                {
                    var why = (e.Message + " " + (c?.StderrTail() ?? "")).Trim();
                    _errors[name] = why;
                    Log.Write($"mcp {name} failed: {why}");
                    c?.Dispose();
                }
            }
        }
    }

    public IReadOnlyDictionary<string, string> Errors { get { Connect(); return _errors; } }
    public IReadOnlyDictionary<string, McpClient> Clients { get { Connect(); return _clients; } }

    /// <summary>Function schemas for the model, in the same format as the built-in tools.</summary>
    public IEnumerable<JsonObject> Schemas()
    {
        Connect();
        return _tools.Values.Select(e => (JsonObject)e.Schema.DeepClone());
    }

    public bool Has(string agentToolName) { Connect(); return _tools.ContainsKey(agentToolName); }

    /// <summary>Run an MCP tool for the agent. Returns the same {…} / {"error": …} shape as the built-in tools.</summary>
    public JsonObject Call(string agentToolName, JsonObject args)
    {
        Connect();
        if (!_tools.TryGetValue(agentToolName, out var e)) return new JsonObject { ["error"] = $"There is no MCP tool named {agentToolName}." };
        try
        {
            var r = _clients[e.Server].CallTool(e.Tool, (JsonObject)args.DeepClone());
            var text = McpClient.ResultText(r);
            if (r.Bool("isError")) return new JsonObject { ["error"] = text == "" ? "The MCP tool reported an error." : text };
            var res = new JsonObject { ["result"] = text };
            if (r["structuredContent"] is JsonNode sc) res["structured"] = sc.DeepClone();
            return res;
        }
        catch (McpException ex) { return new JsonObject { ["error"] = ex.Message }; }
    }

    public void Dispose()
    {
        lock (_lock) { foreach (var c in _clients.Values) c.Dispose(); _clients.Clear(); }
    }
}
