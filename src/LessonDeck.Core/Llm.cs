using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace LessonDeck;

public class LlmException(string message) : Exception(message);

/// <summary>A chat model with tool calling. Messages and replies use the OpenAI chat.completions format.</summary>
public interface ILlm
{
    /// <summary>Returns the assistant message: role, content, optional tool_calls and reasoning_content.</summary>
    JsonObject Chat(JsonArray messages, JsonArray? tools = null);
    long UsedTokens { get; }
}

/// <summary>
/// OpenAI-compatible chat.completions client (DeepSeek, Qwen, …).
/// DeepSeek's thinking mode returns reasoning_content; when tools are used it must be sent back on later requests,
/// so it is kept on the assistant message and passed through unchanged.
/// </summary>
public sealed class LlmClient : ILlm
{
    static readonly HttpClient Http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        Timeout = TimeSpan.FromSeconds(300),
    };

    readonly Settings _s;
    readonly string _lang;
    long _used;
    public long UsedTokens => Interlocked.Read(ref _used);
    public int MaxRetries { get; init; } = 3;
    public Func<int, TimeSpan> Backoff { get; init; } = n => TimeSpan.FromSeconds(2 << n);

    public LlmClient(Settings s)
    {
        _s = s;
        _lang = s.UiLang();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) throw new LlmException(I18n.T("err_no_key", _lang));
    }

    public static string Endpoint(string baseUrl)
    {
        var b = baseUrl.Trim().TrimEnd('/');
        return b.EndsWith("/chat/completions") ? b : b + "/chat/completions";
    }

    public JsonObject Chat(JsonArray messages, JsonArray? tools = null)
    {
        var body = new JsonObject
        {
            ["model"] = _s.Model,
            ["messages"] = Clean(messages),
            ["temperature"] = _s.Temperature,
        };
        if (tools is { Count: > 0 })
        {
            body["tools"] = tools.DeepClone();
            body["tool_choice"] = "auto";
        }
        var payload = J.Dump(body);
        for (int attempt = 0; ; attempt++)
        {
            HttpResponseMessage resp;
            string text;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint(_s.BaseUrl))
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json"),
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _s.ApiKey.Trim());
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(240));
                resp = Http.Send(req, cts.Token);
                using var rd = new StreamReader(resp.Content.ReadAsStream(cts.Token), Encoding.UTF8);
                text = rd.ReadToEnd();
            }
            catch (Exception e) when (e is TaskCanceledException or OperationCanceledException)
            {
                if (attempt < MaxRetries) { Thread.Sleep(Backoff(attempt)); continue; }
                throw new LlmException(I18n.T("err_timeout", _lang));
            }
            catch (HttpRequestException e)
            {
                if (attempt < MaxRetries) { Thread.Sleep(Backoff(attempt)); continue; }
                throw new LlmException(I18n.T("err_conn", _lang) + " (" + e.Message + ")");
            }
            var code = (int)resp.StatusCode;
            if (code is 429 or 500 or 502 or 503 or 504 && attempt < MaxRetries)
            {
                Thread.Sleep(Backoff(attempt));
                continue;
            }
            if (!resp.IsSuccessStatusCode) throw new LlmException(Explain(resp.StatusCode, text, _lang));
            var d = J.Parse(text) as JsonObject ?? throw new LlmException(I18n.T("err_other", _lang) + Short(text));
            Interlocked.Add(ref _used, (long)(d.ObjOf("usage").Dbl("total_tokens") ?? 0));
            var choice = d.ArrOf("choices").FirstOrDefault();
            var m = choice.ObjOf("message");
            var outMsg = new JsonObject { ["role"] = "assistant", ["content"] = m.Str("content") };
            if (m.Has("reasoning_content")) outMsg["reasoning_content"] = m.Str("reasoning_content");
            var calls = new JsonArray();
            foreach (var tc in m.ArrOf("tool_calls"))
            {
                var f = tc.ObjOf("function");
                var args = f.Str("arguments");
                calls.Add(new JsonObject
                {
                    ["id"] = tc.Str("id"), ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = f.Str("name"), ["arguments"] = args == "" ? "{}" : args },
                });
            }
            if (calls.Count > 0) outMsg["tool_calls"] = calls;
            return outMsg;
        }
    }

    /// <summary>Only the fields the API understands (our own bookkeeping such as "display" is dropped).</summary>
    static JsonArray Clean(JsonArray messages)
    {
        var a = new JsonArray();
        foreach (var m in messages.OfType<JsonObject>())
        {
            var o = new JsonObject();
            foreach (var k in new[] { "role", "content", "tool_calls", "tool_call_id", "reasoning_content" })
                if (m.TryGetPropertyValue(k, out var v) && v != null) o[k] = v.DeepClone();
            if (!o.ContainsKey("content")) o["content"] = "";
            a.Add(o);
        }
        return a;
    }

    static string Short(string s) => s.Length > 300 ? s[..300] : s;

    public static string Explain(HttpStatusCode status, string body, string lang)
    {
        var low = body.ToLowerInvariant();
        var code = (int)status;
        if (code == 401 || low.Contains("invalid api key") || low.Contains("authentication")) return I18n.T("err_auth", lang);
        if (code == 402 || low.Contains("insufficient") || low.Contains("balance")) return I18n.T("err_balance", lang);
        if (code == 429) return I18n.T("err_rate", lang);
        if (code == 404 || low.Contains("model not exist") || low.Contains("model_not_found")) return I18n.T("err_model", lang);
        return I18n.T("err_other", lang) + $"HTTP {code} " + Short(body);
    }
}

/// <summary>For tests: returns replies from a function.</summary>
public sealed class ScriptedLlm(Func<JsonArray, JsonArray?, JsonObject> script) : ILlm
{
    public List<JsonArray> Calls { get; } = [];
    public long UsedTokens { get; set; }
    public long TokensPerCall { get; init; }

    public JsonObject Chat(JsonArray messages, JsonArray? tools = null)
    {
        Calls.Add((JsonArray)messages.DeepClone());
        UsedTokens += TokensPerCall;
        return script(messages, tools);
    }

    public static JsonObject ToolCall(string name, JsonObject args, int idx = 0) => new()
    {
        ["role"] = "assistant", ["content"] = "",
        ["tool_calls"] = new JsonArray(new JsonObject
        {
            ["id"] = $"call_{name}_{idx}", ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = name, ["arguments"] = J.Dump(args) },
        }),
    };

    public static JsonObject Say(string text) => new() { ["role"] = "assistant", ["content"] = text };
}
