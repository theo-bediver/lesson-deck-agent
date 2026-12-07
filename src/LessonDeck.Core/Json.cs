using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LessonDeck;

/// <summary>JSON helpers. Decks, messages and tool arguments are kept as JsonNode trees, like dicts in the model's own format.</summary>
public static class J
{
    public static readonly JsonSerializerOptions Opts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep Chinese readable in files
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public static readonly JsonSerializerOptions Pretty = new(Opts) { WriteIndented = true };

    public static string Dump(JsonNode? n, bool pretty = false) =>
        n is null ? "null" : n.ToJsonString(pretty ? Pretty : Opts);

    public static JsonNode? Parse(string s)
    {
        try { return JsonNode.Parse(s); } catch (JsonException) { return null; }
    }

    public static JsonObject Obj(params (string k, JsonNode? v)[] kv)
    {
        var o = new JsonObject();
        foreach (var (k, v) in kv) o[k] = v;
        return o;
    }

    public static JsonArray Arr(IEnumerable<JsonNode?> items)
    {
        var a = new JsonArray();
        foreach (var x in items) a.Add(x);
        return a;
    }

    public static JsonArray Strs(IEnumerable<string> items) => Arr(items.Select(s => (JsonNode?)JsonValue.Create(s)));

    public static JsonNode? Clone(this JsonNode? n) => n?.DeepClone();

    /// <summary>String value of a field, or "" (numbers are converted).</summary>
    public static string Str(this JsonNode? n, string key)
    {
        var v = n is JsonObject o && o.TryGetPropertyValue(key, out var x) ? x : null;
        return AsStr(v);
    }

    public static string AsStr(JsonNode? v)
    {
        if (v is not JsonValue jv) return "";
        if (jv.TryGetValue(out string? s)) return s ?? "";
        if (jv.TryGetValue(out double d)) return Num(d);
        if (jv.TryGetValue(out bool b)) return b ? "true" : "false";
        return jv.ToJsonString();
    }

    public static double? Dbl(this JsonNode? n, string key)
    {
        var v = n is JsonObject o && o.TryGetPropertyValue(key, out var x) ? x : null;
        return AsDbl(v);
    }

    public static double? AsDbl(JsonNode? v)
    {
        if (v is not JsonValue jv) return null;
        if (jv.TryGetValue(out double d)) return d;
        if (jv.TryGetValue(out long l)) return l;
        if (jv.TryGetValue(out int i)) return i;
        if (jv.TryGetValue(out decimal m)) return (double)m;
        return null;
    }

    public static bool IsNumber(JsonNode? v) => v is JsonValue jv && jv.GetValueKind() == JsonValueKind.Number;
    public static bool IsString(JsonNode? v) => v is JsonValue jv && jv.GetValueKind() == JsonValueKind.String;

    public static bool Bool(this JsonNode? n, string key)
    {
        var v = n is JsonObject o && o.TryGetPropertyValue(key, out var x) ? x : null;
        if (v is not JsonValue jv) return false;
        return jv.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => jv.GetValue<string>() is "true" or "1",
            JsonValueKind.Number => AsDbl(jv) != 0,
            _ => false,
        };
    }

    public static JsonArray ArrOf(this JsonNode? n, string key) =>
        n is JsonObject o && o.TryGetPropertyValue(key, out var x) && x is JsonArray a ? a : new JsonArray();

    public static JsonObject ObjOf(this JsonNode? n, string key) =>
        n is JsonObject o && o.TryGetPropertyValue(key, out var x) && x is JsonObject a ? a : new JsonObject();

    public static bool Has(this JsonNode? n, string key) =>
        n is JsonObject o && o.TryGetPropertyValue(key, out var x) && x is not null && !(IsString(x) && AsStr(x) == "")
        && !(x is JsonArray arr && arr.Count == 0);

    /// <summary>Format a number the way Python's :g does for our purposes: 20 → "20", 2.5 → "2.5".</summary>
    public static string Num(double d) =>
        d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString() : d.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
}
