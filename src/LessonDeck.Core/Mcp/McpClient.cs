using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace LessonDeck.Mcp;

/// <summary>How to start one MCP server (same shape as Claude Desktop's "mcpServers" entries).</summary>
public class McpServerConfig
{
    public string Command { get; set; } = "";
    public List<string> Args { get; set; } = [];
    public Dictionary<string, string> Env { get; set; } = [];
}

public class McpException(string message) : Exception(message);

/// <summary>
/// A minimal Model Context Protocol client over stdio, written by hand (no SDK), like the rest of the core.
/// The protocol is JSON-RPC 2.0 with one JSON message per line:
///   1. initialize               → the server says who it is and what it supports
///   2. notifications/initialized (a notification: no id, no reply)
///   3. tools/list               → name, description and inputSchema (a JSON Schema) of each tool
///   4. tools/call               → run one tool; the result is a list of content blocks (text, image, …)
/// A background thread reads the server's output, so replies, notifications and requests from the server
/// can arrive in any order; each request waits for the reply with its own id.
/// </summary>
public sealed class McpClient : IDisposable
{
    public const string ProtocolVersion = "2025-06-18";

    readonly TextReader _in;
    readonly TextWriter _out;
    readonly Process? _proc;
    readonly object _writeLock = new();
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    readonly StringBuilder _stderr = new();
    long _nextId;
    volatile bool _closed;

    public string Name { get; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);
    public JsonObject ServerInfo { get; private set; } = new();
    public JsonObject ServerCapabilities { get; private set; } = new();
    public string NegotiatedVersion { get; private set; } = "";

    /// <summary>Talk to a server over any pair of streams (used by tests and by <see cref="Start"/>).</summary>
    public McpClient(string name, TextReader fromServer, TextWriter toServer, Process? proc = null)
    {
        Name = name; _in = fromServer; _out = toServer; _proc = proc;
        new Thread(ReadLoop) { IsBackground = true, Name = "mcp-read-" + name }.Start();
    }

    /// <summary>Start a server as a child process and talk to it over its stdin/stdout.</summary>
    public static McpClient Start(string name, McpServerConfig cfg)
    {
        if (cfg.Command.Trim() == "") throw new McpException($"MCP server '{name}' has no command.");
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        // On Windows, npx / uvx / python launchers are often .cmd or .bat scripts, which Process.Start cannot run
        // directly; going through cmd.exe /c finds them on PATH the same way a terminal does.
        if (OperatingSystem.IsWindows() && !cfg.Command.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(cfg.Command);
        }
        else psi.FileName = cfg.Command;
        foreach (var a in cfg.Args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in cfg.Env) psi.Environment[k] = v;
        Process p;
        try { p = Process.Start(psi) ?? throw new McpException($"Could not start '{cfg.Command}'."); }
        catch (System.ComponentModel.Win32Exception e) { throw new McpException($"Could not start '{cfg.Command}': {e.Message}"); }
        var c = new McpClient(name, p.StandardOutput, p.StandardInput, p);
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (c._stderr) if (c._stderr.Length < 8000) c._stderr.AppendLine(e.Data); };
        p.BeginErrorReadLine(); // servers log to stderr; reading it keeps the pipe from filling up and blocking them
        return c;
    }

    /// <summary>The last lines the server wrote to stderr (useful when it fails to start).</summary>
    public string StderrTail()
    {
        lock (_stderr) { var s = _stderr.ToString().Trim(); return s.Length > 1500 ? "…" + s[^1500..] : s; }
    }

    // ---------------- protocol ----------------

    public JsonObject Initialize(string clientName = "lesson-deck-agent", string clientVersion = "0.5.0")
    {
        var r = Request("initialize", new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = clientName, ["version"] = clientVersion },
        });
        ServerInfo = r.ObjOf("serverInfo");
        ServerCapabilities = r.ObjOf("capabilities");
        NegotiatedVersion = r.Str("protocolVersion");
        Notify("notifications/initialized");
        return r;
    }

    /// <summary>All tools, following nextCursor pages.</summary>
    public List<JsonObject> ListTools()
    {
        var tools = new List<JsonObject>();
        string? cursor = null;
        for (int page = 0; page < 50; page++)
        {
            var p = new JsonObject();
            if (cursor != null) p["cursor"] = cursor;
            var r = Request("tools/list", p);
            tools.AddRange(r.ArrOf("tools").OfType<JsonObject>().Select(t => (JsonObject)t.DeepClone()));
            cursor = r.Str("nextCursor");
            if (cursor == "") break;
        }
        return tools;
    }

    /// <summary>Run one tool. Tool failures come back with isError = true (not as an exception), so the model can react.</summary>
    public JsonObject CallTool(string tool, JsonObject? arguments = null) =>
        Request("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments ?? new JsonObject() });

    /// <summary>The text blocks of a tools/call result joined together; other block types are summarised.</summary>
    public static string ResultText(JsonObject result)
    {
        var parts = new List<string>();
        foreach (var b in result.ArrOf("content").OfType<JsonObject>())
            parts.Add(b.Str("type") switch
            {
                "text" => b.Str("text"),
                "image" or "audio" => $"[{b.Str("type")} {b.Str("mimeType")}]",
                "resource_link" => $"[resource {b.Str("uri")}]",
                "resource" => b.ObjOf("resource").Has("text") ? b.ObjOf("resource").Str("text") : $"[resource {b.ObjOf("resource").Str("uri")}]",
                var t => $"[{t}]",
            });
        if (parts.Count == 0 && result["structuredContent"] is JsonNode sc) parts.Add(J.Dump(sc));
        return string.Join("\n", parts);
    }

    // ---------------- JSON-RPC ----------------

    public JsonObject Request(string method, JsonObject? @params = null)
    {
        if (_closed) throw new McpException($"MCP server '{Name}' is not running. {StderrTail()}".Trim());
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (@params != null) msg["params"] = @params;
        Send(msg);
        if (!tcs.Task.Wait(Timeout))
        {
            _pending.TryRemove(id, out _);
            Notify("notifications/cancelled", new JsonObject { ["requestId"] = id, ["reason"] = "timeout" });
            throw new McpException($"MCP server '{Name}' did not answer {method} within {Timeout.TotalSeconds:0} s.");
        }
        var reply = tcs.Task.Result;
        if (reply["error"] is JsonObject err)
            throw new McpException($"MCP server '{Name}' returned an error for {method}: {err.Str("message")} (code {err.Str("code")})");
        return reply.ObjOf("result");
    }

    public void Notify(string method, JsonObject? @params = null)
    {
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (@params != null) msg["params"] = @params;
        try { Send(msg); } catch (McpException) { }
    }

    void Send(JsonObject msg)
    {
        var line = J.Dump(msg); // compact JSON never contains a raw newline, so one message = one line
        lock (_writeLock)
        {
            try { _out.Write(line + "\n"); _out.Flush(); }
            catch (IOException e) { throw new McpException($"Lost the connection to MCP server '{Name}': {e.Message}"); }
            catch (ObjectDisposedException) { throw new McpException($"MCP server '{Name}' is closed."); }
        }
    }

    void ReadLoop()
    {
        try
        {
            string? line;
            while ((line = _in.ReadLine()) != null)
            {
                if (line.Trim() == "" || J.Parse(line) is not JsonObject m) continue; // ignore stray non-JSON output
                bool hasId = m.TryGetPropertyValue("id", out var idNode) && idNode != null;
                if (m.ContainsKey("method"))
                {
                    // A request from the server (it has an id) needs an answer; notifications (no id) are just dropped.
                    if (hasId) Reply(idNode!, m.Str("method"));
                    continue;
                }
                if (hasId && J.AsDbl(idNode) is double d && _pending.TryRemove((long)d, out var tcs)) tcs.TrySetResult(m);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        _closed = true;
        foreach (var id in _pending.Keys)
            if (_pending.TryRemove(id, out var t))
                t.TrySetResult(new JsonObject { ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "server closed the connection. " + StderrTail() } });
    }

    void Reply(JsonNode id, string method)
    {
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone() };
        if (method == "ping") msg["result"] = new JsonObject();
        else msg["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"Method not supported by this client: {method}" };
        try { Send(msg); } catch (McpException) { }
    }

    public void Dispose()
    {
        _closed = true;
        try { _out.Dispose(); } catch { } // closing stdin is the polite way to ask a stdio server to exit
        if (_proc is { } p)
        {
            try { if (!p.WaitForExit(2000)) p.Kill(entireProcessTree: true); } catch { }
            p.Dispose();
        }
    }
}
