using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace LessonDeck.Render;

/// <summary>Read teacher uploads: txt / md / docx / pdf / pptx.</summary>
public static class Documents
{
    public const int MaxChars = 8000;
    public static readonly HashSet<string> TextExt = [".txt", ".md", ".csv", ".json"];
    public static readonly HashSet<string> ImageExt = [".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp"];

    static Documents() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Text files from Notepad on Chinese Windows are often GBK; try UTF-8 first, then GB18030, then Big5.</summary>
    public static string ReadText(string path)
    {
        var raw = File.ReadAllBytes(path);
        if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF) return Encoding.UTF8.GetString(raw, 3, raw.Length - 3);
        if (raw.Length >= 2 && raw[0] == 0xFF && raw[1] == 0xFE) return Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
        foreach (var enc in new[] { 65001, 54936, 950 })
        {
            try
            {
                var e = Encoding.GetEncoding(enc, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                return e.GetString(raw);
            }
            catch (DecoderFallbackException) { }
            catch (ArgumentException) { }
        }
        return Encoding.UTF8.GetString(raw);
    }

    public static string Extract(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (TextExt.Contains(ext)) return ReadText(path);
        return ext switch
        {
            ".docx" => Docx(path),
            ".pptx" => Pptx(path),
            ".pdf" => Pdf(path),
            _ when ImageExt.Contains(ext) => "(This is an image. Reference it in the `image` field of a bullets slide.)",
            ".doc" or ".ppt" => throw new Tools.ToolError($"Old {ext} files cannot be read. Ask the teacher to re-save it as {ext}x."),
            _ => throw new Tools.ToolError($"Cannot read {ext} files yet."),
        };
    }

    static XNamespace Wn => "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    static XNamespace An => "http://schemas.openxmlformats.org/drawingml/2006/main";
    static XNamespace Pn => "http://schemas.openxmlformats.org/presentationml/2006/main";
    static XNamespace Rn => "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    static string Docx(string path)
    {
        var pkg = OpcPackage.Open(path);
        var main = pkg.Related("", "officeDocument") ?? "word/document.xml";
        var body = pkg.Xml(main).Root!.Element(Wn + "body");
        if (body == null) return "";
        var parts = new List<string>();
        foreach (var el in body.Elements())
        {
            if (el.Name == Wn + "p")
            {
                var t = ParaText(el);
                if (t.Trim() != "") parts.Add(t);
            }
            else if (el.Name == Wn + "tbl")
                foreach (var tr in el.Descendants(Wn + "tr"))
                    parts.Add(string.Join(" | ", tr.Elements(Wn + "tc").Select(tc => string.Join(" ", tc.Elements(Wn + "p").Select(ParaText)).Trim())));
        }
        return string.Join("\n", parts);
    }

    static string ParaText(XElement p)
    {
        var sb = new StringBuilder();
        foreach (var e in p.Descendants())
        {
            if (e.Name == Wn + "t") sb.Append(e.Value);
            else if (e.Name == Wn + "tab") sb.Append('\t');
            else if (e.Name == Wn + "br") sb.Append('\n');
        }
        return sb.ToString();
    }

    static string Pptx(string path)
    {
        var pkg = OpcPackage.Open(path);
        const string pres = "ppt/presentation.xml";
        var rels = pkg.Rels(pres);
        var outp = new List<string>();
        int i = 0;
        foreach (var sid in pkg.Xml(pres).Root!.Element(Pn + "sldIdLst")?.Elements(Pn + "sldId") ?? [])
        {
            i++;
            var rel = rels.FirstOrDefault(r => r.Id == (string?)sid.Attribute(Rn + "id"));
            if (rel == null) continue;
            var part = OpcPackage.Resolve(pres, rel.Target);
            if (!pkg.Has(part)) continue;
            var texts = pkg.Xml(part).Descendants(Pn + "txBody")
                .Select(tb => string.Join("\n", tb.Elements(An + "p").Select(p => string.Concat(p.Descendants(An + "t").Select(t => t.Value)))).Trim())
                .Where(t => t != "");
            outp.Add($"--- slide {i} ---\n" + string.Join("\n", texts));
        }
        return string.Join("\n", outp);
    }

    static string Pdf(string path)
    {
#if PDFPIG
        using var doc = UglyToad.PdfPig.PdfDocument.Open(path);
        var sb = new StringBuilder();
        foreach (var page in doc.GetPages())
        {
            var text = UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor.ContentOrderTextExtractor.GetText(page);
            sb.AppendLine(text);
        }
        var s = sb.ToString();
        if (s.Trim() == "") return "(This PDF has no text layer; it is probably a scan. Ask the teacher for a Word/text version or the key points.)";
        return s;
#else
        throw new Tools.ToolError("PDF reading is not available in this build. Ask the teacher for a Word or text version.");
#endif
    }

    public static JsonObject Read(string path, int offset = 0)
    {
        var text = Extract(path);
        offset = Math.Clamp(offset, 0, text.Length);
        var chunk = text.Substring(offset, Math.Min(MaxChars, text.Length - offset));
        var res = new JsonObject { ["file"] = Path.GetFileName(path), ["total_chars"] = text.Length, ["offset"] = offset, ["text"] = chunk };
        if (offset + MaxChars < text.Length) res["more"] = $"More content follows; call again with offset={offset + MaxChars}.";
        return res;
    }
}

public static class TemplateInspector
{
    public static JsonObject Inspect(string path)
    {
        var r = new DeckRenderer(path);
        var layouts = new JsonArray();
        foreach (var l in r.Layouts.Take(12))
            layouts.Add(new JsonObject
            {
                ["name"] = l.Name, ["has_title"] = l.Phs.Any(p => p.Type is "title" or "ctrTitle"),
                ["body_placeholders"] = l.Phs.Count(p => p.Type is "body" or "obj"),
            });
        double ratio = (double)r.W / r.H;
        var size = Math.Abs(ratio - 16.0 / 9) < 0.05 ? "16:9" : Math.Abs(ratio - 4.0 / 3) < 0.05 ? "4:3" : $"{ratio:0.00}:1";
        int existing;
        using (var z = ZipFile.OpenRead(path)) existing = z.Entries.Count(e => e.FullName.StartsWith("ppt/slides/slide") && e.FullName.EndsWith(".xml"));
        bool usable = r.Layouts.Any(l => l.Phs.Any(p => p.Type is "title" or "ctrTitle"));
        return new JsonObject
        {
            ["file"] = Path.GetFileName(path), ["slide_size"] = size, ["existing_slides"] = existing, ["layouts"] = layouts,
            ["will_use"] = r.LayoutSummary(), ["theme"] = r.ThemeSummary(),
            ["note"] = (usable
                ? "The template has standard title layouts; the deck will reuse its title style, backgrounds and colours."
                : "The template has no standard title placeholders; the deck will reuse its backgrounds and theme colours, and titles/body will be drawn by the program.")
                + " The template's existing slides are not kept.",
        };
    }
}
