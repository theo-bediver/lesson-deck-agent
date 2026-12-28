using System.Text;
using System.Text.Json.Nodes;
using LessonDeck.Mcp;
using LessonDeck.Tools;

namespace LessonDeck.Tests;

/// <summary>
/// A tiny stdio MCP server, run by the test exe itself (LessonDeck.Tests fake-mcp-server), so the tests
/// exercise a real child process and real pipes without any network or Node/Python install.
/// It also sends a notification and a ping request before some replies, as real servers may.
/// </summary>
public static class FakeMcpServer
{
    public static int Run()
    {
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        bool initialized = false;
        void Send(JsonObject m) => output.Write(J.Dump(m) + "\n");
        JsonObject Result(JsonNode? id, JsonObject r) => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = r };
        JsonObject Text(string t, bool isError = false) =>
            new() { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = t }), ["isError"] = isError };
        JsonObject Tool(string name, string desc, JsonObject props, params string[] req) => new()
        {
            ["name"] = name, ["description"] = desc,
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = props, ["required"] = J.Strs(req) },
        };

        string? line;
        while ((line = input.ReadLine()) != null)
        {
            if (J.Parse(line) is not JsonObject m) continue;
            var id = m["id"];
            var p = m.ObjOf("params");
            switch (m.Str("method"))
            {
                case "initialize":
                    Send(Result(id, new JsonObject
                    {
                        ["protocolVersion"] = p.Str("protocolVersion"),
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "fake-mcp", ["version"] = "1.0" },
                    }));
                    break;
                case "notifications/initialized":
                    initialized = true;
                    break;
                case "tools/list" when !initialized:
                    Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = -32002, ["message"] = "not initialized" } });
                    break;
                case "tools/list":
                    if (p.Str("cursor") == "")
                        Send(Result(id, new JsonObject
                        {
                            ["tools"] = new JsonArray(
                                Tool("echo", "Echo the text back", new JsonObject { ["text"] = new JsonObject { ["type"] = "string" } }, "text"),
                                Tool("add", "Add two numbers", new JsonObject { ["a"] = new JsonObject { ["type"] = "number" }, ["b"] = new JsonObject { ["type"] = "number" } }, "a", "b")),
                            ["nextCursor"] = "page2",
                        }));
                    else
                        Send(Result(id, new JsonObject { ["tools"] = new JsonArray(Tool("fail", "Always fails", new JsonObject())) }));
                    break;
                case "tools/call":
                    Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/message", ["params"] = new JsonObject { ["level"] = "info", ["data"] = "working" } });
                    Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "srv-1", ["method"] = "ping" });
                    var args = p.ObjOf("arguments");
                    Send(Result(id, p.Str("name") switch
                    {
                        "echo" => Text(args.Str("text")),
                        "add" => new JsonObject
                        {
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = J.Num((args.Dbl("a") ?? 0) + (args.Dbl("b") ?? 0)) }),
                            ["structuredContent"] = new JsonObject { ["sum"] = (args.Dbl("a") ?? 0) + (args.Dbl("b") ?? 0) },
                        },
                        "fail" => Text("this tool always fails", isError: true),
                        var n => Text("unknown tool " + n, isError: true),
                    }));
                    break;
                default:
                    if (id != null && m.ContainsKey("method"))
                        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" } });
                    break; // replies to our ping, other notifications: ignore
            }
        }
        return 0;
    }

    /// <summary>How to start this fake server as a child process.</summary>
    public static McpServerConfig Config()
    {
        var exe = Environment.ProcessPath!;
        var cfg = new McpServerConfig { Command = exe };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            cfg.Args.Add(typeof(FakeMcpServer).Assembly.Location); // started as `dotnet LessonDeck.Tests.dll`
        cfg.Args.Add("fake-mcp-server");
        return cfg;
    }
}

public static class McpTests
{
    [Test]
    public static void HandshakeListAndCall()
    {
        using var c = McpClient.Start("fake", FakeMcpServer.Config());
        c.Initialize();
        Assert.Equal("fake-mcp", c.ServerInfo.Str("name"));
        Assert.Equal(McpClient.ProtocolVersion, c.NegotiatedVersion);

        var tools = c.ListTools(); // two pages, joined
        Assert.Equal("echo,add,fail", string.Join(",", tools.Select(t => t.Str("name"))));

        var echo = c.CallTool("echo", new JsonObject { ["text"] = "你好，老师" });
        Assert.Equal("你好，老师", McpClient.ResultText(echo), "Chinese survives the pipe");
        Assert.Equal("5", McpClient.ResultText(c.CallTool("add", new JsonObject { ["a"] = 2, ["b"] = 3 })));
        Assert.True(c.CallTool("fail").Bool("isError"), "tool errors come back as isError, not exceptions");

        try { c.Request("resources/list"); Assert.True(false, "unknown method should throw"); }
        catch (McpException e) { Assert.Contains("Method not found", e.Message); }
    }

    [Test]
    public static void MissingCommandGivesAClearError()
    {
        try
        {
            using var c = McpClient.Start("nope", new McpServerConfig { Command = "lda-no-such-command-xyz" });
            c.Timeout = TimeSpan.FromSeconds(5);
            c.Initialize();
            Assert.True(false, "should fail");
        }
        catch (McpException e) { Assert.True(e.Message.Length > 0, "a readable McpException, not a crash or a hang"); }
    }

    [Test]
    public static void ConfigFileFormat()
    {
        var cfg = McpHub.Parse("""
            {"mcpServers": {
              "everything": {"command": "npx", "args": ["-y", "@modelcontextprotocol/server-everything"]},
              "off": {"command": "x", "disabled": true},
              "withenv": {"command": "uvx", "args": ["mcp-server-time"], "env": {"TZ": "Asia/Shanghai"}}
            }}
            """);
        Assert.Equal("everything,withenv", string.Join(",", cfg.Keys));
        Assert.Equal("-y @modelcontextprotocol/server-everything", string.Join(" ", cfg["everything"].Args));
        Assert.Equal("Asia/Shanghai", cfg["withenv"].Env["TZ"]);
        Assert.Equal("mcp__my_server__get_time", McpHub.ToolName("my server", "get.time"));
        Assert.True(McpHub.Load(Path.Combine(Program.Tmp, "missing.json")) == null, "no file = MCP off");
    }

    [Test]
    public static void AgentToolsIncludeMcpInChatOnly()
    {
        using var hub = new McpHub(new() { ["fake"] = FakeMcpServer.Config() });
        var ws = Path.Combine(Program.Tmp, "ws");
        Directory.CreateDirectory(ws);
        Ctx Make(string mode) => new()
        {
            Workspace = ws, Session = new Session(Path.Combine(Program.Tmp, "sessions"), null),
            Memory = new Memory(Path.Combine(Program.Tmp, "memory.json")), Mode = mode, Mcp = hub,
        };

        var chat = Make("chat");
        var names = ToolBox.SchemasFor(chat).Select(s => s.ObjOf("function").Str("name")).ToList();
        Assert.True(names.Contains("mcp__fake__echo") && names.Contains("list_files"), string.Join(",", names));
        var r = ToolBox.Dispatch("mcp__fake__echo", new JsonObject { ["text"] = "hi" }, chat);
        Assert.Equal("hi", r.Str("result"));
        Assert.Equal(5.0, ToolBox.Dispatch("mcp__fake__add", new JsonObject { ["a"] = 2, ["b"] = 3 }, chat).ObjOf("structured").Dbl("sum"));
        Assert.Contains("always fails", ToolBox.Dispatch("mcp__fake__fail", new JsonObject(), chat).Str("error"));

        var night = Make("outline"); // unattended phase: no outside tools
        Assert.True(!ToolBox.SchemasFor(night).Any(s => s.ObjOf("function").Str("name").StartsWith("mcp__")), "hidden in unattended runs");
        Assert.Contains("not available", ToolBox.Dispatch("mcp__fake__echo", new JsonObject { ["text"] = "x" }, night).Str("error"));
    }

    /// <summary>A model that calls one MCP tool, then answers with what it got back.</summary>
    sealed class OneCallLlm : ILlm
    {
        public long UsedTokens => 0;
        public JsonArray? LastTools;
        public JsonObject Chat(JsonArray messages, JsonArray? tools = null)
        {
            LastTools = tools;
            var last = (JsonObject)messages[^1]!;
            if (last.Str("role") == "tool") return new JsonObject { ["role"] = "assistant", ["content"] = "Tool said: " + J.Parse(last.Str("content")).Str("result") };
            return new JsonObject
            {
                ["role"] = "assistant", ["content"] = "",
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["id"] = "call_1", ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = "mcp__fake__echo", ["arguments"] = """{"text":"七年级生物"}""" },
                }),
            };
        }
    }

    [Test]
    public static void AgentLoopCallsAnMcpTool()
    {
        using var hub = new McpHub(new() { ["fake"] = FakeMcpServer.Config() });
        var ws = Path.Combine(Program.Tmp, "ws");
        Directory.CreateDirectory(ws);
        var sess = new Session(Path.Combine(Program.Tmp, "sessions"), null);
        var mem = new Memory(Path.Combine(Program.Tmp, "memory.json"));
        var ctx = new Ctx { Workspace = ws, Session = sess, Memory = mem, Mcp = hub };
        var events = new List<JsonObject>();
        var final = new Agent(new OneCallLlm(), sess, mem, ctx, e => events.Add(e), reflect: false).Run("test");
        Assert.Equal("Tool said: 七年级生物", final);
        Assert.True(events.Any(e => e.Str("type") == "tool_result" && e.Str("name") == "mcp__fake__echo" && e.Bool("ok")), "tool_result event");
    }
}
