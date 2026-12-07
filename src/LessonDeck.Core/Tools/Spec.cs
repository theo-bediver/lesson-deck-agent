using System.Text.Json.Nodes;

namespace LessonDeck.Tools;

/// <summary>
/// Deck draft (DeckSpec) format and validation.
/// The weaker the model, the more "good enough" must be checked by code: every field has a length/count limit,
/// and violations go back to the model as concrete errors to fix.
/// Lengths are in width units: one Chinese character = 1, one Latin letter/digit ≈ 0.55.
/// </summary>
public static class Spec
{
    public static double Width(string s)
    {
        double w = 0;
        foreach (var c in s) w += c > 0x2E80 ? 1.0 : 0.55;
        return w;
    }

    public record SlideType(string[] Req, string[] Opt, string Doc);

    public static readonly Dictionary<string, SlideType> Types = new()
    {
        ["title"] = new(["title"], ["subtitle"], "Cover. title = lesson topic; subtitle = subject, grade, teacher"),
        ["section"] = new(["title"], ["subtitle"], "Section divider, e.g. 'Part 1: Structure of viruses'"),
        ["bullets"] = new(["title", "bullets"], ["emphasis", "image"],
            "Key points. bullets: 1-6 items, each ≤40 units; emphasis: one key takeaway ≤30 units; image: path of an uploaded image"),
        ["two_column"] = new(["title", "left_heading", "left_bullets", "right_heading", "right_bullets"], [],
            "Side-by-side comparison. 1-5 items per side, each ≤28 units"),
        ["question"] = new(["title", "question"], ["hint", "answer"],
            "Class question. question ≤60 units, hint ≤40 units; answer goes into the speaker notes only"),
        ["steps"] = new(["title", "steps"], ["caption"],
            "Process / steps. steps: 2-6 items {name ≤8 units, desc ≤30 units}; caption ≤40 units"),
        ["quiz"] = new(["title", "questions"], [],
            "Quiz. questions: 1-2 items {q ≤60 units, options: 2-4 each ≤20 units, answer: index of the correct option (0-based), explain ≤60 units}"),
        ["summary"] = new(["title", "points"], [], "Summary. points: 2-6 items, each ≤40 units"),
    };

    static readonly (string k, string v)[] TeachFields =
    [
        ("minutes", "about how many minutes this slide takes (number)"),
        ("key_point", "the one thing the teacher must make clear (≤60 units)"),
        ("activity", "what students do (≤40 units)"),
        ("transition", "the sentence that leads into the next slide (≤60 units)"),
        ("notes_extra", "other notes: follow-up questions, board work, common mistakes (≤300 units)"),
    ];

    static readonly Dictionary<string, int> Limits = new()
    {
        ["title"] = 26, ["subtitle"] = 40, ["emphasis"] = 30, ["question"] = 60, ["hint"] = 40, ["caption"] = 40,
        ["left_heading"] = 12, ["right_heading"] = 12, ["key_point"] = 60, ["activity"] = 40, ["transition"] = 60,
        ["notes_extra"] = 300, ["answer"] = 200,
    };

    public static string Doc()
    {
        var lines = new List<string> { "Each slide is a JSON object whose `type` is one of:" };
        lines.AddRange(Types.Select(kv => $"- {kv.Key}: {kv.Value.Doc}"));
        lines.Add("Every slide except the cover also needs the teaching fields: " + string.Join("; ", TeachFields.Select(f => $"{f.k} = {f.v}")));
        lines.Add("Length unit: one Chinese character = 1, one Latin letter ≈ 0.55 (so 40 units ≈ 70 English characters).");
        return string.Join("\n", lines);
    }

    static string Cut(string s, int n) => s.Length > n ? s[..n] : s;

    public static List<string> Validate(int i, JsonObject s)
    {
        var errs = new List<string>();
        var kind = s.Str("type");
        var n = i + 1;
        if (!Types.TryGetValue(kind, out var ty))
            return [$"Slide {n}: type '{kind}' is not supported. Use one of: {string.Join(", ", Types.Keys)}."];
        foreach (var f in ty.Req)
            if (!s.Has(f)) errs.Add($"Slide {n} ({kind}): missing field '{f}'.");
        foreach (var (f, lim) in Limits)
        {
            if (s[f] is JsonValue v && J.IsString(v))
            {
                var w = Width(J.AsStr(v));
                if (w > lim) errs.Add($"Slide {n}: {f} is too long (~{Math.Ceiling(w)} units, limit {lim}). Shorten it or split the slide.");
            }
        }

        void ListCheck(string field, int lo, int hi, int each)
        {
            if (!s.ContainsKey(field) || s[field] is null) return;
            if (s[field] is not JsonArray a || a.Any(x => !J.IsString(x)))
            {
                errs.Add($"Slide {n}: {field} must be a list of strings.");
                return;
            }
            if (a.Count < lo || a.Count > hi)
                errs.Add($"Slide {n}: {field} has {a.Count} items, expected {lo}-{hi}; split into two slides if needed.");
            for (int j = 0; j < a.Count; j++)
            {
                var x = J.AsStr(a[j]);
                if (Width(x) > each) errs.Add($"Slide {n}: {field} item {j + 1} is too long (limit {each} units): {Cut(x, 24)}…");
            }
        }

        switch (kind)
        {
            case "bullets": ListCheck("bullets", 1, 6, 40); break;
            case "two_column": ListCheck("left_bullets", 1, 5, 28); ListCheck("right_bullets", 1, 5, 28); break;
            case "summary": ListCheck("points", 2, 6, 40); break;
            case "steps":
                if (s["steps"] is not JsonArray st || st.Count < 2 || st.Count > 6) errs.Add($"Slide {n}: steps must have 2-6 items.");
                else
                    for (int j = 0; j < st.Count; j++)
                    {
                        if (st[j] is not JsonObject x || !x.Has("name")) { errs.Add($"Slide {n}: step {j + 1} needs a name."); continue; }
                        if (Width(x.Str("name")) > 8) errs.Add($"Slide {n}: step name '{x.Str("name")}' exceeds 8 units.");
                        if (Width(x.Str("desc")) > 30) errs.Add($"Slide {n}: description of step '{x.Str("name")}' exceeds 30 units.");
                    }
                break;
            case "quiz":
                if (s["questions"] is not JsonArray qs || qs.Count < 1 || qs.Count > 2)
                    errs.Add($"Slide {n}: questions must have 1-2 items; put more questions on another slide.");
                else
                    for (int j = 0; j < qs.Count; j++)
                    {
                        if (qs[j] is not JsonObject q) { errs.Add($"Slide {n}: question {j + 1} is malformed."); continue; }
                        var opts = q["options"] as JsonArray;
                        if (!q.Has("q")) errs.Add($"Slide {n}: question {j + 1} is missing 'q'.");
                        if (opts == null || opts.Count < 2 || opts.Count > 4) errs.Add($"Slide {n}: question {j + 1} needs 2-4 options.");
                        else if (opts.Any(o => Width(J.AsStr(o)) > 20)) errs.Add($"Slide {n}: question {j + 1} has an option longer than 20 units.");
                        var a = q["answer"];
                        var ai = J.AsDbl(a);
                        if (!J.IsNumber(a) || ai is null || ai != Math.Floor(ai.Value) || opts == null || ai < 0 || ai >= opts.Count)
                            errs.Add($"Slide {n}: question {j + 1} 'answer' must be the 0-based index of the correct option.");
                        if (Width(q.Str("q")) > 60) errs.Add($"Slide {n}: question {j + 1} text exceeds 60 units.");
                    }
                break;
        }
        if (kind != "title" && s.ContainsKey("minutes") && !J.IsNumber(s["minutes"]))
            errs.Add($"Slide {n}: minutes must be a number.");
        return errs;
    }

    /// <summary>Slide numbers missing key_point or transition.</summary>
    public static List<int> MissingTeaching(JsonArray slides) =>
        slides.Select((s, i) => (s, i)).Where(x => x.s.Str("type") != "title" && !(x.s.Has("key_point") && x.s.Has("transition")))
            .Select(x => x.i + 1).ToList();

    public static string NotesText(JsonObject s, string lang = "zh")
    {
        var parts = new List<string>();
        if (s.Has("minutes"))
        {
            var m = J.AsDbl(s["minutes"]);
            parts.Add(I18n.T("minutes", lang, ("m", m is double d ? J.Num(d) : s.Str("minutes"))));
        }
        if (s.Has("key_point")) parts.Add(I18n.T("key_point", lang) + s.Str("key_point"));
        if (s.Has("activity")) parts.Add(I18n.T("activity", lang) + s.Str("activity"));
        if (s.Str("type") == "question" && s.Has("answer")) parts.Add(I18n.T("answer", lang) + s.Str("answer"));
        if (s.Str("type") == "quiz")
        {
            int j = 0;
            foreach (var q in s.ArrOf("questions"))
            {
                j++;
                var ai = J.AsDbl(q?["answer"]);
                var ans = ai is double d && d >= 0 && d < 4 ? "ABCD"[(int)d].ToString() : "?";
                parts.Add(I18n.T("quiz_answer", lang, ("n", j), ("a", ans)) + q.Str("explain"));
            }
        }
        if (s.Has("notes_extra")) parts.Add(s.Str("notes_extra"));
        if (s.Has("transition")) parts.Add(I18n.T("transition", lang) + "“" + s.Str("transition").Trim('“', '”', '"') + "”");
        return string.Join("\n", parts);
    }
}
