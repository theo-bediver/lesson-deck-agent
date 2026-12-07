using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace LessonDeck.Server;

/// <summary>
/// A small HTTP/1.1 server for the app UI. It listens on 127.0.0.1 only, so nobody else on the network can reach it.
/// One request per connection (Connection: close); enough for a single local user and simple to get right.
/// </summary>
public sealed class HttpServer : IDisposable
{
    readonly TcpListener _listener;
    readonly Func<Request, Response> _handler;
    readonly CancellationTokenSource _cts = new();
    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}";
    public Action<string>? Log { get; set; }

    public HttpServer(Func<Request, Response> handler, int preferredPort = 0)
    {
        _handler = handler;
        _listener = Bind(preferredPort);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    static TcpListener Bind(int preferred)
    {
        if (preferred > 0)
        {
            for (int p = preferred; p < preferred + 20; p++)
            {
                try { var l = new TcpListener(IPAddress.Loopback, p); l.Start(); return l; }
                catch (SocketException) { }
            }
        }
        var any = new TcpListener(IPAddress.Loopback, 0);
        any.Start();
        return any;
    }

    public void Start() => _ = AcceptLoop();

    async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (Exception) { if (_cts.IsCancellationRequested) return; continue; }
            _ = Task.Run(() => Serve(c));
        }
    }

    async Task Serve(TcpClient client)
    {
        using var _ = client;
        client.NoDelay = true;
        var stream = client.GetStream();
        Request? req = null;
        try
        {
            req = await Request.Read(stream);
            if (req == null) return;
            Response resp;
            try { resp = _handler(req); }
            catch (HttpError he) { resp = Response.Text(he.Message, he.Status); }
            catch (Exception e) { Log?.Invoke($"handler error {req.Path}: {e}"); resp = Response.Text("Internal error: " + e.Message, 500); }
            await resp.Write(stream, _cts.Token);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }
        catch (Exception e) { Log?.Invoke($"connection error {req?.Path}: {e}"); }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch (SocketException) { }
    }
}

public sealed class HttpError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed class Request
{
    public string Method { get; private init; } = "GET";
    public string Path { get; private init; } = "/";
    public Dictionary<string, string> Query { get; } = new();
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body { get; private set; } = [];

    const int MaxHeader = 64 * 1024;
    const long MaxBody = 300L * 1024 * 1024;

    public static async Task<Request?> Read(Stream s)
    {
        var head = new List<byte>(1024);
        var buf = new byte[1];
        // read until CRLFCRLF
        while (true)
        {
            int n = await s.ReadAsync(buf);
            if (n == 0) return null;
            head.Add(buf[0]);
            int c = head.Count;
            if (c >= 4 && head[c - 4] == 13 && head[c - 3] == 10 && head[c - 2] == 13 && head[c - 1] == 10) break;
            if (c > MaxHeader) throw new IOException("header too large");
        }
        var lines = Encoding.UTF8.GetString(head.ToArray()).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2) return null;
        var target = first[1];
        var qi = target.IndexOf('?');
        var req = new Request { Method = first[0].ToUpperInvariant(), Path = Uri.UnescapeDataString(qi >= 0 ? target[..qi] : target) };
        if (qi >= 0)
            foreach (var kv in target[(qi + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var p = kv.Split('=', 2);
                req.Query[Uri.UnescapeDataString(p[0])] = p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')) : "";
            }
        foreach (var l in lines.Skip(1))
        {
            var i = l.IndexOf(':');
            if (i > 0) req.Headers[l[..i].Trim()] = l[(i + 1)..].Trim();
        }
        if (req.Headers.TryGetValue("Content-Length", out var cl) && long.TryParse(cl, out var len) && len > 0)
        {
            if (len > MaxBody) throw new IOException("body too large");
            var body = new byte[len];
            int got = 0;
            while (got < len)
            {
                int n = await s.ReadAsync(body.AsMemory(got, (int)(len - got)));
                if (n == 0) throw new IOException("unexpected end of body");
                got += n;
            }
            req.Body = body;
        }
        return req;
    }

    public JsonObject Json()
    {
        var n = Body.Length == 0 ? null : J.Parse(Encoding.UTF8.GetString(Body));
        return n as JsonObject ?? throw new HttpError(400, "expected a JSON object");
    }

    /// <summary>Files from a multipart/form-data body.</summary>
    public List<(string field, string filename, byte[] data)> Files()
    {
        var res = new List<(string, string, byte[])>();
        var ct = Headers.GetValueOrDefault("Content-Type", "");
        var bi = ct.IndexOf("boundary=", StringComparison.OrdinalIgnoreCase);
        if (bi < 0) return res;
        var boundary = ct[(bi + 9)..].Trim().Trim('"');
        var sep = Encoding.ASCII.GetBytes("--" + boundary);
        var body = Body.AsSpan();
        int pos = IndexOf(body, sep, 0);
        while (pos >= 0)
        {
            int start = pos + sep.Length;
            if (start + 2 > body.Length || (body[start] == '-' && body[start + 1] == '-')) break;
            start += 2; // CRLF
            int headEnd = IndexOf(body, "\r\n\r\n"u8, start);
            if (headEnd < 0) break;
            var headers = Encoding.UTF8.GetString(body[start..headEnd]);
            int dataStart = headEnd + 4;
            int next = IndexOf(body, sep, dataStart);
            if (next < 0) break;
            int dataEnd = next - 2; // CRLF before the boundary
            string field = Attr(headers, "name"), file = FileName(headers);
            if (file != "") res.Add((field, file, body[dataStart..Math.Max(dataStart, dataEnd)].ToArray()));
            pos = next;
        }
        return res;
    }

    /// <summary>Browsers send the UTF-8 name as-is; .NET clients use filename* (RFC 5987) or an encoded word (RFC 2047).</summary>
    static string FileName(string headers)
    {
        var star = System.Text.RegularExpressions.Regex.Match(headers, @"filename\*=(?:UTF-8|utf-8)''([^;\r\n]+)");
        if (star.Success) return Uri.UnescapeDataString(star.Groups[1].Value.Trim('"'));
        var f = Attr(headers, "filename");
        var enc = System.Text.RegularExpressions.Regex.Match(f, @"^=\?utf-8\?B\?([A-Za-z0-9+/=]+)\?=$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return enc.Success ? Encoding.UTF8.GetString(Convert.FromBase64String(enc.Groups[1].Value)) : f;
    }

    static string Attr(string headers, string name)
    {
        var m = System.Text.RegularExpressions.Regex.Match(headers, $@"\b{name}=""([^""]*)""");
        return m.Success ? m.Groups[1].Value : "";
    }

    static int IndexOf(ReadOnlySpan<byte> hay, ReadOnlySpan<byte> needle, int from)
    {
        if (from >= hay.Length) return -1;
        int i = hay[from..].IndexOf(needle);
        return i < 0 ? -1 : i + from;
    }
}

public class Response
{
    public int Status { get; init; } = 200;
    public string ContentType { get; init; } = "application/json; charset=utf-8";
    public byte[] Body { get; init; } = [];
    public Dictionary<string, string> Headers { get; } = new();
    /// <summary>For streamed responses (server-sent events): called with the open stream after headers are sent.</summary>
    public Func<Stream, CancellationToken, Task>? Writer { get; init; }

    public static Response Json(JsonNode? n, int status = 200) => new() { Status = status, Body = Encoding.UTF8.GetBytes(J.Dump(n)) };
    public static Response Text(string s, int status = 200, string type = "text/plain; charset=utf-8") =>
        new() { Status = status, ContentType = type, Body = Encoding.UTF8.GetBytes(s) };
    public static Response Html(string s) => Text(s, 200, "text/html; charset=utf-8");

    public static Response File(string path, string? downloadName = null)
    {
        var r = new Response { ContentType = MimeOf(path), Body = System.IO.File.ReadAllBytes(path) };
        if (downloadName != null)
            r.Headers["Content-Disposition"] = "attachment; filename*=UTF-8''" + Uri.EscapeDataString(downloadName);
        return r;
    }

    public static Response Stream(Func<Stream, CancellationToken, Task> writer, string type = "text/event-stream; charset=utf-8") =>
        new() { ContentType = type, Writer = writer };

    static string MimeOf(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".svg" => "image/svg+xml",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".md" or ".txt" => "text/plain; charset=utf-8",
        _ => "application/octet-stream",
    };

    static string Reason(int s) => s switch
    {
        200 => "OK", 400 => "Bad Request", 404 => "Not Found", 405 => "Method Not Allowed", 409 => "Conflict", 500 => "Internal Server Error",
        _ => "Status",
    };

    public async Task Write(Stream s, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {Status} {Reason(Status)}\r\n");
        sb.Append($"Content-Type: {ContentType}\r\n");
        sb.Append("Connection: close\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n");
        foreach (var (k, v) in Headers) sb.Append($"{k}: {v}\r\n");
        if (Writer == null) sb.Append($"Content-Length: {Body.Length}\r\n");
        sb.Append("\r\n");
        await s.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ct);
        if (Writer != null) await Writer(s, ct);
        else await s.WriteAsync(Body, ct);
        await s.FlushAsync(ct);
    }
}
