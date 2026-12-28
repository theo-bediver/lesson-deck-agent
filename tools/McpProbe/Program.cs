using System.Text;
using System.Text.Json.Nodes;
using LessonDeck;
using LessonDeck.Mcp;

// Usage:
//   dotnet run --project tools/McpProbe -- <command> [args...] [--call <tool> [key=value ...] | [<json>]]
//   dotnet run --project tools/McpProbe -- --config [path\to\mcp.json]
// Examples:
//   dotnet run --project tools/McpProbe -- npx -y @modelcontextprotocol/server-everything
//   dotnet run --project tools/McpProbe -- npx -y @modelcontextprotocol/server-everything --call echo message=你好
Console.OutputEncoding = new UTF8Encoding(false);
if (args.Length == 0)
{
    Console.WriteLine("usage: McpProbe <command> [args...] [--call <tool> key=value ...]\n       McpProbe --config [mcp.json]");
    return 2;
}

if (args[0] == "--config") // check every server in mcp.json, the way the app will load them
{
    var path = args.Length > 1 ? args[1] : McpHub.ConfigPath;
    var hub = McpHub.Load(path);
    if (hub == null) { Console.WriteLine($"No servers in {path}"); return 1; }
    using (hub)
    {
        foreach (var (name, c) in hub.Clients) Console.WriteLine($"OK   {name}: {c.ServerInfo.Str("name")} {c.ServerInfo.Str("version")}");
        foreach (var (name, err) in hub.Errors) Console.WriteLine($"FAIL {name}: {err}");
        Console.WriteLine("\nTools the agent will see:");
        foreach (var s in hub.Schemas()) Console.WriteLine("  " + s.ObjOf("function").Str("name"));
        return hub.Errors.Count == 0 ? 0 : 1;
    }
}

var callAt = Array.IndexOf(args, "--call");
var server = callAt < 0 ? args : args[..callAt];
var cfg = new McpServerConfig { Command = server[0] };
cfg.Args.AddRange(server[1..]);

using var client = McpClient.Start("probe", cfg);
client.Timeout = TimeSpan.FromSeconds(120); // the first npx / uvx run downloads the server
try
{
    Console.WriteLine($"> initialize ({string.Join(" ", server)})");
    client.Initialize();
    Console.WriteLine($"  server: {client.ServerInfo.Str("name")} {client.ServerInfo.Str("version")}, protocol {client.NegotiatedVersion}");

    Console.WriteLine("> tools/list");
    var tools = client.ListTools();
    foreach (var t in tools)
    {
        var props = string.Join(", ", t.ObjOf("inputSchema").ObjOf("properties").Select(p => p.Key));
        var desc = t.Str("description").Split('\n')[0];
        Console.WriteLine($"  - {t.Str("name")}({props})  {(desc.Length > 70 ? desc[..70] + "…" : desc)}");
    }
    Console.WriteLine($"  {tools.Count} tools");

    if (callAt >= 0)
    {
        if (callAt + 1 >= args.Length) { Console.WriteLine("--call needs a tool name"); return 2; }
        var tool = args[callAt + 1];
        var rest = args[(callAt + 2)..];
        JsonObject callArgs;
        if (rest.Length == 1 && rest[0].TrimStart().StartsWith('{'))
            callArgs = J.Parse(rest[0]) as JsonObject ?? throw new McpException("The arguments are not valid JSON.");
        else
        {
            // key=value pairs are easier to type in PowerShell than JSON; numbers and true/false keep their type
            callArgs = new JsonObject();
            foreach (var kv in rest)
            {
                var i = kv.IndexOf('=');
                if (i <= 0) throw new McpException($"Expected key=value, got '{kv}'.");
                var v = kv[(i + 1)..];
                callArgs[kv[..i]] = double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
                    ? JsonValue.Create(d) : v is "true" or "false" ? JsonValue.Create(v == "true") : JsonValue.Create(v);
            }
        }
        Console.WriteLine($"> tools/call {tool} {J.Dump(callArgs)}");
        var r = client.CallTool(tool, callArgs);
        Console.WriteLine((r.Bool("isError") ? "  ERROR: " : "  ") + McpClient.ResultText(r).Replace("\n", "\n  "));
        return r.Bool("isError") ? 1 : 0;
    }
    return 0;
}
catch (McpException e)
{
    Console.WriteLine("FAILED: " + e.Message);
    var err = client.StderrTail();
    if (err != "") Console.WriteLine("server stderr:\n" + err);
    return 1;
}
