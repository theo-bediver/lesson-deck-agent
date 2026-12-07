using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LessonDeck.Tools;

namespace LessonDeck.Render;

/// <summary>
/// Renders a deck draft to .pptx.
/// - With a template: keep its masters, backgrounds, theme colours and fonts; drop the template's own slides; put titles into the
///   template's title placeholders when it has them; draw body content as text boxes and shapes in theme colours.
/// - Without a template: a built-in clean 16:9 theme.
/// Font sizes are computed so text fits; anything that cannot fit is reported so the model can split the slide.
/// </summary>
public sealed class DeckRenderer
{
    public const long Inch = 914400;
    static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    static readonly HashSet<string> TitleTypes = ["title", "ctrTitle"];
    static readonly HashSet<string> BodyTypes = ["body", "obj"];
    const string PresPart = "ppt/presentation.xml";

    public record PhInfo(string Type, string Idx, XElement Ph, long X, long Y, long W, long H);
    public record LayoutInfo(string Part, string Name, List<PhInfo> Phs);

    readonly OpcPackage _pkg;
    readonly string _lang;
    readonly bool _templated;
    readonly string? _font;
    public List<string> Issues { get; } = [];
    public long W { get; }
    public long H { get; }
    long M => (long)(W * 0.045); // side margin
    readonly string _masterPart;
    readonly List<LayoutInfo> _layouts;
    LayoutInfo _layTitle, _laySection, _layBody;
    string _notesMasterPart = "";
    string _notesBodyIdx = "1";
    int _slideCount;

    public DeckRenderer(string? template, string lang = "zh")
    {
        _lang = lang;
        _templated = template != null;
        _pkg = template != null ? OpcPackage.Open(template) : PptxParts.BuiltIn();
        _font = _templated ? null : PptxParts.CjkFont;
        var pres = _pkg.Xml(PresPart);
        var sz = pres.Root!.Element(P + "sldSz");
        W = (long?)sz?.Attribute("cx") ?? 12192000;
        H = (long?)sz?.Attribute("cy") ?? 6858000;
        var firstMasterRid = (string?)pres.Root.Element(P + "sldMasterIdLst")?.Elements(P + "sldMasterId").FirstOrDefault()?.Attribute(R + "id")
                             ?? throw new InvalidDataException("The template has no slide master.");
        _masterPart = OpcPackage.Resolve(PresPart, _pkg.Rels(PresPart).First(r => r.Id == firstMasterRid).Target);
        _layouts = ReadLayouts();
        if (_templated) ClearSlides();
        EnsureNotesMaster();
        (_layTitle, _laySection, _layBody) = PickLayouts();
    }

    public OpcPackage Package => _pkg;

    // ---------------- template reading ----------------
    static (long x, long y, long w, long h)? Xfrm(XElement sp)
    {
        var x = sp.Element(P + "spPr")?.Element(A + "xfrm");
        var off = x?.Element(A + "off");
        var ext = x?.Element(A + "ext");
        if (off == null || ext == null) return null;
        return ((long)off.Attribute("x")!, (long)off.Attribute("y")!, (long)ext.Attribute("cx")!, (long)ext.Attribute("cy")!);
    }

    List<PhInfo> Placeholders(string part)
    {
        var res = new List<PhInfo>();
        var tree = _pkg.Xml(part).Root!.Element(P + "cSld")?.Element(P + "spTree");
        if (tree == null) return res;
        foreach (var sp in tree.Elements(P + "sp"))
        {
            var ph = sp.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph");
            if (ph == null) continue;
            var type = (string?)ph.Attribute("type") ?? "obj";
            var idx = (string?)ph.Attribute("idx") ?? "0";
            var xf = Xfrm(sp);
            res.Add(new PhInfo(type, idx, new XElement(ph), xf?.x ?? -1, xf?.y ?? -1, xf?.w ?? -1, xf?.h ?? -1));
        }
        return res;
    }

    List<LayoutInfo> ReadLayouts()
    {
        var master = _pkg.Xml(_masterPart);
        var masterPhs = Placeholders(_masterPart);
        var rels = _pkg.Rels(_masterPart);
        var list = new List<LayoutInfo>();
        foreach (var id in master.Root!.Element(P + "sldLayoutIdLst")?.Elements(P + "sldLayoutId") ?? [])
        {
            var rel = rels.FirstOrDefault(r => r.Id == (string?)id.Attribute(R + "id"));
            if (rel == null) continue;
            var part = OpcPackage.Resolve(_masterPart, rel.Target);
            if (!_pkg.Has(part)) continue;
            var name = (string?)_pkg.Xml(part).Root!.Element(P + "cSld")?.Attribute("name") ?? "";
            // placeholders without their own position inherit it from the master placeholder of the same kind
            var phs = Placeholders(part).Select(ph =>
            {
                if (ph.W > 0) return ph;
                var mt = ph.Type switch { "ctrTitle" => "title", "subTitle" or "obj" => "body", _ => ph.Type };
                var m = masterPhs.FirstOrDefault(x => x.Type == mt) ?? masterPhs.FirstOrDefault(x => x.Idx == ph.Idx && ph.Idx != "0");
                return m == null ? ph : ph with { X = m.X, Y = m.Y, W = m.W, H = m.H };
            }).ToList();
            list.Add(new LayoutInfo(part, name, phs));
        }
        if (list.Count == 0) throw new InvalidDataException("The template has no slide layouts.");
        return list;
    }

    (LayoutInfo, LayoutInfo, LayoutInfo) PickLayouts()
    {
        var blank = _layouts.OrderBy(l => l.Phs.Count).First();
        if (!_templated) return (blank, blank, blank); // built-in theme: blank layout everywhere, everything is drawn
        bool HasT(LayoutInfo l, string t) => l.Phs.Any(p => p.Type == t);
        bool AnyTitle(LayoutInfo l) => l.Phs.Any(p => TitleTypes.Contains(p.Type));
        var title = _layouts.FirstOrDefault(l => HasT(l, "ctrTitle")) ?? _layouts[0];
        var section = _layouts.FirstOrDefault(l => (l.Name.Contains("section", StringComparison.OrdinalIgnoreCase) || l.Name.Contains('节')) && AnyTitle(l)) ?? title;
        var titleOnly = _layouts.Where(l => HasT(l, "title") && !l.Phs.Any(p => BodyTypes.Contains(p.Type))).ToList();
        var withTitle = _layouts.Where(l => HasT(l, "title")).ToList();
        var body = (titleOnly.Count > 0 ? titleOnly : withTitle.Count > 0 ? withTitle : [blank])[0];
        return (title, section, body);
    }

    public JsonObject LayoutSummary() => new()
    {
        ["cover"] = _layTitle.Name, ["section"] = _laySection.Name, ["content"] = _layBody.Name,
    };

    public IReadOnlyList<LayoutInfo> Layouts => _layouts;

    void ClearSlides()
    {
        var pres = _pkg.Xml(PresPart);
        var root = pres.Root!;
        root.Element(P + "sldIdLst")?.Remove();
        root.Element(P + "custShowLst")?.Remove(); // custom shows point at slides
        foreach (var e in root.Descendants().Where(e => e.Name.LocalName == "sectionLst").ToList()) // slide sections (p14)
        {
            var ext = e.Parent;
            e.Remove();
            if (ext is { Name.LocalName: "ext" } && !ext.HasElements) ext.Remove();
        }
        var extLst = root.Element(P + "extLst");
        if (extLst != null && !extLst.HasElements) extLst.Remove();
        _pkg.SetXml(PresPart, pres);
        _pkg.SetRels(PresPart, _pkg.Rels(PresPart).Where(r => !r.Type.EndsWith("/slide")));
    }

    void EnsureNotesMaster()
    {
        var existing = _pkg.Related(PresPart, "notesMaster");
        if (existing != null && _pkg.Has(existing))
        {
            _notesMasterPart = existing;
            var body = Placeholders(existing).FirstOrDefault(p => p.Type == "body");
            _notesBodyIdx = body?.Idx ?? "1";
            return;
        }
        // templates saved without a notes master: add one (with its own theme) so slides can carry speaker notes
        var theme = _pkg.NextName("ppt/theme/theme{0}.xml");
        var masterTheme = _pkg.Related(_masterPart, "theme");
        var colors = masterTheme != null ? ReadTheme(_pkg.Bytes(masterTheme)).colors : new();
        foreach (var (k, v) in PptxParts.DefaultColors) colors.TryAdd(k, v);
        _pkg.SetXml(theme, PptxParts.Theme("Notes", colors), PptxParts.CtTheme);
        _notesMasterPart = _pkg.NextName("ppt/notesMasters/notesMaster{0}.xml");
        _pkg.SetXml(_notesMasterPart, PptxParts.NotesMaster(W, H), PptxParts.CtNotesMaster);
        _pkg.SetRels(_notesMasterPart, [new("rId1", OpcPackage.RT + "theme", OpcPackage.RelativeTarget(_notesMasterPart, theme), false)]);
        _notesBodyIdx = "3";
        var rid = _pkg.AddRel(PresPart, OpcPackage.RT + "notesMaster", _notesMasterPart);
        var pres = _pkg.Xml(PresPart);
        var root = pres.Root!;
        var lst = new XElement(P + "notesMasterIdLst", new XElement(P + "notesMasterId", new XAttribute(R + "id", rid)));
        root.Element(P + "sldMasterIdLst")!.AddAfterSelf(lst);
        _pkg.SetXml(PresPart, pres);
    }

    public static (Dictionary<string, string> colors, Dictionary<string, (string latin, string ea)> fonts) ReadTheme(byte[] themeXml)
    {
        var xml = Encoding.UTF8.GetString(themeXml);
        var colors = new Dictionary<string, string>();
        foreach (var name in PptxParts.DefaultColors.Keys)
        {
            var m = Regex.Match(xml, $@"<a:{name}>\s*<a:(?:srgbClr val|sysClr[^>]*lastClr)=""([0-9A-Fa-f]{{6}})""");
            if (m.Success) colors[name] = m.Groups[1].Value.ToUpperInvariant();
        }
        var fonts = new Dictionary<string, (string, string)>();
        foreach (var kind in new[] { "majorFont", "minorFont" })
        {
            var m = Regex.Match(xml, $@"<a:{kind}>.*?<a:latin typeface=""([^""]*)"".*?<a:ea typeface=""([^""]*)""", RegexOptions.Singleline);
            if (m.Success) fonts[kind] = (m.Groups[1].Value, m.Groups[2].Value);
        }
        return (colors, fonts);
    }

    public JsonObject ThemeSummary()
    {
        var t = _pkg.Related(_masterPart, "theme");
        if (t == null) return new JsonObject();
        var (colors, fonts) = ReadTheme(_pkg.Bytes(t));
        var c = new JsonObject();
        foreach (var (k, v) in colors) c[k] = v;
        var f = new JsonObject();
        foreach (var (k, v) in fonts) f[k] = new JsonObject { ["latin"] = v.latin, ["ea"] = v.ea };
        return new JsonObject { ["colors"] = c, ["fonts"] = f };
    }

    // ---------------- text fitting ----------------
    /// <summary>Largest font size at which all paragraphs fit. Returns (size, fits).</summary>
    public static (double pt, bool ok) FitPt(IList<string> paras, long wEmu, long hEmu, double maxPt, double minPt, double gapPt = 6)
    {
        double wPt = wEmu / 12700.0 - 14, hPt = hEmu / 12700.0 - 10;
        for (double pt = maxPt; pt >= minPt; pt -= 1)
        {
            double cap = Math.Max(1.0, wPt / pt);
            double lines = paras.Sum(p => Math.Max(1, Math.Ceiling(Spec.Width(p) / cap)));
            if (lines * pt * 1.3 + gapPt * Math.Max(0, paras.Count - 1) <= hPt) return (pt, true);
        }
        return (minPt, false);
    }

    // ---------------- slide building ----------------
    sealed class SlideXml
    {
        public readonly StringBuilder Shapes = new();
        public string Background = "";
        public string Part = "";
        int _id = 1;
        public int NextId() => ++_id;
        public readonly List<(string rid, string target)> Images = [];
    }

    static string Clr(string scheme, double brightness = 0)
    {
        if (scheme.Length == 6 && Regex.IsMatch(scheme, "^[0-9A-Fa-f]{6}$")) return $"<a:srgbClr val=\"{scheme}\"/>";
        if (brightness <= 0) return $"<a:schemeClr val=\"{scheme}\"/>";
        int off = (int)Math.Round(brightness * 100000), mod = 100000 - off;
        return $"<a:schemeClr val=\"{scheme}\"><a:lumMod val=\"{mod}\"/><a:lumOff val=\"{off}\"/></a:schemeClr>";
    }

    string RunXml(string text, double size, bool bold, string color)
    {
        var lang = _lang == "en" ? "en-US" : "zh-CN";
        var sb = new StringBuilder();
        sb.Append($"<a:r><a:rPr lang=\"{lang}\" altLang=\"{(lang == "en-US" ? "zh-CN" : "en-US")}\" sz=\"{(int)Math.Round(size * 100)}\" b=\"{(bold ? 1 : 0)}\" dirty=\"0\">");
        sb.Append($"<a:solidFill>{Clr(color)}</a:solidFill>");
        if (_font != null) sb.Append($"<a:latin typeface=\"{_font}\"/><a:ea typeface=\"{_font}\"/>");
        sb.Append($"</a:rPr><a:t>{Xml.Esc(text)}</a:t></a:r>");
        return sb.ToString();
    }

    static string Xfrm(long x, long y, long w, long h) =>
        $"<a:xfrm><a:off x=\"{x}\" y=\"{y}\"/><a:ext cx=\"{Math.Max(0, w)}\" cy=\"{Math.Max(0, h)}\"/></a:xfrm>";

    void Text(SlideXml s, long x, long y, long w, long h, IEnumerable<string> paras, double size, bool bold = false,
        string color = "tx1", string align = "l", string anchor = "t", bool bullets = false, double minSize = 14, string where = "")
    {
        var ps = paras.Select(p => p ?? "").Where(p => p.Trim() != "").ToList();
        var (pt, ok) = FitPt(ps, w, h, size, minSize);
        if (!ok) Issues.Add($"{where}: too much text even at the minimum font size; shorten it or split the slide.");
        var id = s.NextId();
        var sb = s.Shapes;
        sb.Append($"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"TextBox {id}\"/><p:cNvSpPr txBox=\"1\"/><p:nvPr/></p:nvSpPr>");
        sb.Append($"<p:spPr>{Xfrm(x, y, w, h)}<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom><a:noFill/></p:spPr>");
        sb.Append($"<p:txBody><a:bodyPr wrap=\"square\" lIns=\"45720\" tIns=\"45720\" rIns=\"45720\" bIns=\"45720\" anchor=\"{anchor}\" rtlCol=\"0\"><a:noAutofit/></a:bodyPr><a:lstStyle/>");
        if (ps.Count == 0) sb.Append("<a:p><a:endParaRPr lang=\"zh-CN\"/></a:p>");
        foreach (var p in ps)
        {
            sb.Append($"<a:p><a:pPr algn=\"{align}\"" + (bullets ? " marL=\"342900\" indent=\"-342900\"" : "") + ">");
            sb.Append("<a:spcAft><a:spcPts val=\"600\"/></a:spcAft>");
            sb.Append(bullets ? "<a:buFont typeface=\"Arial\"/><a:buChar char=\"•\"/>" : "<a:buNone/>");
            sb.Append("</a:pPr>");
            sb.Append(RunXml(p, pt, bold, color));
            sb.Append("</a:p>");
        }
        sb.Append("</p:txBody></p:sp>");
    }

    /// <summary>A filled shape, optionally with centred text in it.</summary>
    void Box(SlideXml s, long x, long y, long w, long h, string fill = "accent1", double brightness = 0, string shape = "roundRect",
        string? text = null, double size = 20, string color = "bg1", bool bold = true, string align = "ctr")
    {
        var id = s.NextId();
        var sb = s.Shapes;
        var geom = shape == "roundRect" ? "<a:avLst><a:gd name=\"adj\" fmla=\"val 12000\"/></a:avLst>" : "<a:avLst/>";
        sb.Append($"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"Shape {id}\"/><p:cNvSpPr/><p:nvPr/></p:nvSpPr>");
        sb.Append($"<p:spPr>{Xfrm(x, y, w, h)}<a:prstGeom prst=\"{shape}\">{geom}</a:prstGeom><a:solidFill>{Clr(fill, brightness)}</a:solidFill><a:ln><a:noFill/></a:ln><a:effectLst/></p:spPr>");
        sb.Append("<p:txBody><a:bodyPr wrap=\"square\" lIns=\"91440\" tIns=\"45720\" rIns=\"91440\" bIns=\"45720\" anchor=\"ctr\" rtlCol=\"0\"><a:noAutofit/></a:bodyPr><a:lstStyle/>");
        if (string.IsNullOrEmpty(text)) sb.Append("<a:p><a:pPr algn=\"ctr\"/><a:endParaRPr lang=\"zh-CN\"/></a:p>");
        else sb.Append($"<a:p><a:pPr algn=\"{align}\"><a:buNone/></a:pPr>{RunXml(text, size, bold, color)}</a:p>");
        sb.Append("</p:txBody></p:sp>");
    }

    /// <summary>A placeholder shape copied from the layout (type/idx), filled with text; position is inherited.</summary>
    void PlaceholderText(SlideXml s, PhInfo ph, string text, double? size)
    {
        var id = s.NextId();
        var phXml = "<p:ph" + string.Concat(ph.Ph.Attributes()
            .Where(a => a.Name.LocalName is "type" or "idx" or "orient" or "sz")
            .Select(a => $" {a.Name.LocalName}=\"{Xml.Esc(a.Value)}\"")) + "/>";
        var lang = _lang == "en" ? "en-US" : "zh-CN";
        var sb = s.Shapes;
        sb.Append($"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"{(TitleTypes.Contains(ph.Type) ? "Title" : "Text")} {id}\"/><p:cNvSpPr><a:spLocks noGrp=\"1\"/></p:cNvSpPr><p:nvPr>{phXml}</p:nvPr></p:nvSpPr>");
        sb.Append("<p:spPr/><p:txBody><a:bodyPr/><a:lstStyle/><a:p>");
        if (text != "")
        {
            sb.Append($"<a:r><a:rPr lang=\"{lang}\" altLang=\"{(lang == "en-US" ? "zh-CN" : "en-US")}\" dirty=\"0\"" + (size is double z ? $" sz=\"{(int)Math.Round(z * 100)}\"" : "") + ">");
            if (_font != null) sb.Append($"<a:latin typeface=\"{_font}\"/><a:ea typeface=\"{_font}\"/>");
            sb.Append($"</a:rPr><a:t>{Xml.Esc(text)}</a:t></a:r>");
        }
        else sb.Append($"<a:endParaRPr lang=\"{lang}\"/>");
        sb.Append("</a:p></p:txBody></p:sp>");
    }

    (SlideXml s, LayoutInfo lay, List<PhInfo> phs) NewSlide(string kind)
    {
        var lay = kind switch { "title" => _layTitle, "section" => _laySection, _ => _layBody };
        var keep = new HashSet<string>(TitleTypes);
        if (kind is "title" or "section") keep.Add("subTitle");
        if (kind == "section" && _laySection != _layTitle) keep.UnionWith(BodyTypes);
        var s = new SlideXml();
        if (!_templated)
            s.Background = kind is "title" or "section"
                ? "<p:bg><p:bgPr><a:solidFill><a:schemeClr val=\"accent1\"/></a:solidFill><a:effectLst/></p:bgPr></p:bg>"
                : "<p:bg><p:bgPr><a:solidFill><a:srgbClr val=\"FFFFFF\"/></a:solidFill><a:effectLst/></p:bgPr></p:bg>";
        return (s, lay, lay.Phs.Where(p => keep.Contains(p.Type)).ToList());
    }

    /// <summary>Write the title; return the y where the body area starts.</summary>
    long Title(SlideXml s, List<PhInfo> phs, string txt, string kind = "body", string? sub = null)
    {
        var tph = phs.FirstOrDefault(p => TitleTypes.Contains(p.Type));
        if (tph != null && tph.W > 0)
        {
            var (pt, ok) = FitPt([txt], tph.W, tph.H, kind != "body" ? 40 : 32, 20);
            PlaceholderText(s, tph, txt, !ok || Spec.Width(txt) > 14 ? pt : null);
            if (sub != null)
            {
                var sph = phs.FirstOrDefault(p => p.Type == "subTitle" || BodyTypes.Contains(p.Type));
                if (sph != null) PlaceholderText(s, sph, sub, null);
                else if (sub != "") Text(s, tph.X, tph.Y + tph.H, tph.W, (long)(H * 0.12), [sub], 22, color: "tx1", where: "subtitle");
            }
            var bottom = tph.Y + tph.H;
            return bottom < H * 0.4 ? bottom + (long)(Inch * 0.2) : (long)(Inch * 1.5);
        }
        // no title placeholder: draw it ourselves
        if (kind is "title" or "section")
        {
            var col = _templated ? "tx1" : "bg1";
            Text(s, M, (long)(H * 0.3), W - 2 * M, (long)(H * 0.22), [txt], kind == "title" ? 44 : 38, bold: true, color: col,
                align: "ctr", anchor: "b", minSize: 24, where: "title");
            if (!string.IsNullOrEmpty(sub))
                Text(s, M, (long)(H * 0.55), W - 2 * M, (long)(H * 0.15), [sub], 22, color: col, align: "ctr", where: "subtitle");
            return (long)(H * 0.7);
        }
        Text(s, M, (long)(Inch * 0.4), W - 2 * M, (long)(Inch * 0.9), [txt], 32, bold: true, color: _templated ? "tx1" : "accent1",
            anchor: "ctr", minSize: 22, where: "title");
        return (long)(Inch * 1.5);
    }

    void Footer(SlideXml s, int n)
    {
        if (!_templated)
            Text(s, W - M - Inch, H - (long)(Inch * 0.55), Inch, (long)(Inch * 0.45), [n.ToString()], 12, minSize: 10, color: "tx2", align: "r");
    }

    // ---------------- slide types ----------------
    public void Render(JsonObject deck, string baseDir)
    {
        int i = 0;
        foreach (var s in deck.ArrOf("slides").OfType<JsonObject>())
        {
            i++;
            var t = s.Str("type");
            var where = $"Slide {i}";
            var (sx, lay, phs) = NewSlide(t is "title" or "section" ? t : "body");
            if (t is "title" or "section")
                Title(sx, phs, s.Str("title"), t, s.Str("subtitle"));
            else
            {
                var top = Title(sx, phs, s.Str("title"));
                var area = (x: M, y: top, w: W - 2 * M, h: H - top - (long)(Inch * 0.55));
                switch (t)
                {
                    case "bullets": RBullets(sx, s, area, where, baseDir); break;
                    case "two_column": RTwoColumn(sx, s, area, where); break;
                    case "question": RQuestion(sx, s, area, where); break;
                    case "steps": RSteps(sx, s, area, where); break;
                    case "quiz": RQuiz(sx, s, area, where); break;
                    case "summary": RSummary(sx, s, area, where); break;
                }
                Footer(sx, i);
            }
            AddSlide(sx, lay, Spec.NotesText(s, _lang));
        }
    }

    void RBullets(SlideXml sx, JsonObject s, (long x, long y, long w, long h) a, string where, string baseDir)
    {
        var (x, y, w, h) = a;
        var emph = s.Str("emphasis");
        if (emph != "") h -= Inch;
        var img = s.Str("image");
        var tw = w;
        if (img != "")
        {
            var p = Path.IsPathRooted(img) ? img : Path.Combine(baseDir, img);
            if (File.Exists(p) && ImageSize.Read(p) is { } size)
            {
                tw = (long)(w * 0.56);
                Picture(sx, p, size, x + tw + (long)(Inch * 0.3), y, w - tw - (long)(Inch * 0.3), h);
            }
            else Issues.Add($"{where}: image {img} not found or not a PNG/JPEG/GIF/BMP, skipped.");
        }
        var bl = s.ArrOf("bullets").Select(J.AsStr).ToList();
        Text(sx, x, y, tw, h, bl, bl.Count <= 4 ? 32 : 28, bullets: true, minSize: 16, where: where, anchor: bl.Count <= 3 ? "ctr" : "t");
        if (emph != "")
            Box(sx, x, y + h + (long)(Inch * 0.15), w, (long)(Inch * 0.8), "accent2", 0.8, text: emph, size: 20, color: "accent2");
    }

    void Picture(SlideXml sx, string path, (int w, int h) px, long x, long y, long w, long h)
    {
        double r = Math.Min((double)w / px.w, (double)h / px.h);
        long pw = (long)(px.w * r), ph = (long)(px.h * r);
        var ext = Path.GetExtension(path).ToLowerInvariant().TrimStart('.');
        if (ext == "jpg") ext = "jpeg";
        var media = _pkg.NextName("ppt/media/image{0}." + ext);
        _pkg.Put(media, File.ReadAllBytes(path), "image/" + ext);
        var rid = $"rIdImg{sx.Images.Count + 1}";
        sx.Images.Add((rid, media));
        var id = sx.NextId();
        sx.Shapes.Append($"<p:pic><p:nvPicPr><p:cNvPr id=\"{id}\" name=\"Picture {id}\"/><p:cNvPicPr><a:picLocks noChangeAspect=\"1\"/></p:cNvPicPr><p:nvPr/></p:nvPicPr>");
        sx.Shapes.Append($"<p:blipFill><a:blip r:embed=\"{rid}\"/><a:stretch><a:fillRect/></a:stretch></p:blipFill>");
        sx.Shapes.Append($"<p:spPr>{Xfrm(x + (w - pw) / 2, y + (h - ph) / 2, pw, ph)}<a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></p:spPr></p:pic>");
    }

    void RTwoColumn(SlideXml sx, JsonObject s, (long x, long y, long w, long h) a, string where)
    {
        var (x, y, w, h) = a;
        long gap = (long)(Inch * 0.4), cw = (w - gap) / 2;
        string[] sides = ["left", "right"];
        for (int k = 0; k < 2; k++)
        {
            var side = sides[k];
            long cx = x + k * (cw + gap);
            var col = k == 0 ? "accent1" : "accent2";
            Box(sx, cx, y, cw, h, col, 0.88);
            Box(sx, cx + (long)(Inch * 0.3), y + (long)(Inch * 0.3), cw - (long)(Inch * 0.6), (long)(Inch * 0.7), col, text: s.Str(side + "_heading"), size: 22);
            Text(sx, cx + (long)(Inch * 0.3), y + (long)(Inch * 1.2), cw - (long)(Inch * 0.6), h - (long)(Inch * 1.4),
                s.ArrOf(side + "_bullets").Select(J.AsStr), 26, bullets: true, minSize: 14, where: where + (k == 0 ? " left column" : " right column"));
        }
    }

    void RQuestion(SlideXml sx, JsonObject s, (long x, long y, long w, long h) a, string where)
    {
        var (x, y, w, h) = a;
        long bw = (long)(w * 0.86), bh = (long)(h * 0.7), bx = x + (w - bw) / 2, by = y + (h - bh) / 2;
        Box(sx, bx, by, bw, bh, "accent1", 0.88);
        Box(sx, bx + (long)(Inch * 0.4), by - (long)(Inch * 0.3), (long)(Inch * 1.8), (long)(Inch * 0.6), "accent2", text: I18n.T("think", _lang), size: 20);
        Text(sx, bx + (long)(Inch * 0.5), by + (long)(Inch * 0.5), bw - Inch, bh - (long)(Inch * 1.4), [s.Str("question")], 36, bold: true,
            anchor: "ctr", align: "ctr", minSize: 22, where: where);
        if (s.Has("hint"))
            Text(sx, bx + (long)(Inch * 0.5), by + bh - (long)(Inch * 0.9), bw - Inch, (long)(Inch * 0.7), [I18n.T("hint", _lang) + s.Str("hint")], 18,
                color: "tx2", align: "ctr", where: where + " hint");
    }

    void RSteps(SlideXml sx, JsonObject s, (long x, long y, long w, long h) a, string where)
    {
        var (x, y, w, h) = a;
        var steps = s.ArrOf("steps").OfType<JsonObject>().ToList();
        int n = Math.Max(1, steps.Count);
        if (s.Has("caption")) h -= (long)(Inch * 0.9);
        long arrow = (long)(Inch * 0.45);
        double col = (double)(w - arrow * (n - 1)) / n;
        long d = Math.Min((long)(col * 0.6), (long)(Inch * 1.4));
        long cy = y + (long)(Inch * 0.2);
        for (int k = 0; k < steps.Count; k++)
        {
            var st = steps[k];
            long cx = (long)(x + k * (col + arrow));
            Box(sx, cx + (long)((col - d) / 2), cy, d, d, k % 2 == 0 ? "accent1" : "accent2", shape: "ellipse", text: (k + 1).ToString(), size: d > Inch ? 30 : 22);
            Text(sx, cx, cy + d + (long)(Inch * 0.15), (long)col, (long)(Inch * 0.6), [st.Str("name")], 24, bold: true, align: "ctr", minSize: 16, where: where + " step name");
            if (st.Has("desc"))
                Text(sx, cx, cy + d + (long)(Inch * 0.8), (long)col, h - d - Inch, [st.Str("desc")], 18, align: "ctr", color: "tx2", minSize: 12, where: where + " step description");
            if (k < steps.Count - 1)
                Box(sx, (long)(cx + col + arrow * 0.15), (long)(cy + d / 2.0 - Inch * 0.18), (long)(arrow * 0.7), (long)(Inch * 0.36), "accent3", shape: "rightArrow");
        }
        if (s.Has("caption"))
            Box(sx, x, y + h + (long)(Inch * 0.15), w, (long)(Inch * 0.7), "accent1", 0.85, text: s.Str("caption"), size: 20, color: "accent1");
    }

    void RQuiz(SlideXml sx, JsonObject s, (long x, long y, long w, long h) a, string where)
    {
        var (x, y, w, h) = a;
        var qs = s.ArrOf("questions").OfType<JsonObject>().ToList();
        double bh = (double)h / Math.Max(1, qs.Count);
        for (int j = 0; j < qs.Count; j++)
        {
            var q = qs[j];
            long qy = (long)(y + j * bh);
            Text(sx, x, qy, w, (long)(Inch * 0.9), [$"{j + 1}. {q.Str("q")}"], 24, bold: true, minSize: 16, where: where + " question");
            var opts = q.ArrOf("options").Select(J.AsStr).ToList();
            const int cols = 2;
            long ow = (w - (long)(Inch * 0.3)) / cols;
            long oh = Math.Min((long)(Inch * 0.75), (long)((bh - Inch * 1.1) / 2 - Inch * 0.1));
            for (int k = 0; k < opts.Count && k < 4; k++)
            {
                long ox = x + (k % cols) * (ow + (long)(Inch * 0.3));
                long oy = qy + Inch + (k / cols) * (oh + (long)(Inch * 0.15));
                Box(sx, ox, oy, ow, oh, "accent1", 0.85, text: $"{"ABCD"[k]}. {opts[k]}", size: 20, color: "tx1", bold: false, align: "l");
            }
        }
    }

    void RSummary(SlideXml sx, JsonObject s, (long x, long y, long w, long h) a, string where)
    {
        var (x, y, w, h) = a;
        var pts = s.ArrOf("points").Select(J.AsStr).ToList();
        int cols = pts.Count <= 3 ? 1 : 2, rows = (int)Math.Ceiling(pts.Count / (double)cols);
        long gap = (long)(Inch * 0.25);
        double cw = (double)(w - gap * (cols - 1)) / cols;
        double ch = Math.Min(Inch * 1.4, (double)(h - gap * (rows - 1)) / Math.Max(1, rows));
        for (int k = 0; k < pts.Count; k++)
        {
            long cx = (long)(x + (k % cols) * (cw + gap)), cy = (long)(y + (k / cols) * (ch + gap));
            Box(sx, cx, cy, (long)cw, (long)ch, "accent1", 0.88);
            Box(sx, cx + (long)(Inch * 0.25), cy + (long)(ch / 2 - Inch * 0.3), (long)(Inch * 0.6), (long)(Inch * 0.6), "accent1", shape: "ellipse",
                text: (k + 1).ToString(), size: 18);
            Text(sx, cx + Inch, cy, (long)(cw - Inch * 1.2), (long)ch, [pts[k]], 22, anchor: "ctr", minSize: 14, where: $"{where} point {k + 1}");
        }
    }

    // ---------------- package writing ----------------
    void AddSlide(SlideXml sx, LayoutInfo lay, string notes)
    {
        _slideCount++;
        var part = _pkg.NextName("ppt/slides/slide{0}.xml");
        var xml = $"<p:sld {PptxParts.NsDecl}><p:cSld>{sx.Background}{PptxParts.SpTreeStart}{sx.Shapes}</p:spTree></p:cSld>" +
                  "<p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:sld>";
        _pkg.SetXml(part, xml, PptxParts.CtSlide);
        var rels = new List<OpcPackage.Rel> { new("rId1", OpcPackage.RT + "slideLayout", OpcPackage.RelativeTarget(part, lay.Part), false) };
        rels.AddRange(sx.Images.Select(im => new OpcPackage.Rel(im.rid, OpcPackage.RT + "image", OpcPackage.RelativeTarget(part, im.target), false)));
        if (notes.Trim() != "")
        {
            var np = _pkg.NextName("ppt/notesSlides/notesSlide{0}.xml");
            var paras = string.Concat(notes.Split('\n').Select(l =>
                $"<a:p><a:r><a:rPr lang=\"{(_lang == "en" ? "en-US" : "zh-CN")}\" dirty=\"0\"/><a:t>{Xml.Esc(l)}</a:t></a:r></a:p>"));
            _pkg.SetXml(np, $"<p:notes {PptxParts.NsDecl}><p:cSld>{PptxParts.SpTreeStart}" +
                "<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"Slide Image Placeholder 1\"/><p:cNvSpPr><a:spLocks noGrp=\"1\" noRot=\"1\" noChangeAspect=\"1\"/></p:cNvSpPr><p:nvPr><p:ph type=\"sldImg\"/></p:nvPr></p:nvSpPr><p:spPr/></p:sp>" +
                $"<p:sp><p:nvSpPr><p:cNvPr id=\"3\" name=\"Notes Placeholder 2\"/><p:cNvSpPr><a:spLocks noGrp=\"1\"/></p:cNvSpPr><p:nvPr><p:ph type=\"body\" idx=\"{_notesBodyIdx}\"/></p:nvPr></p:nvSpPr><p:spPr/>" +
                $"<p:txBody><a:bodyPr/><a:lstStyle/>{paras}</p:txBody></p:sp></p:spTree></p:cSld><p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr></p:notes>",
                PptxParts.CtNotesSlide);
            _pkg.SetRels(np, [
                new("rId1", OpcPackage.RT + "notesMaster", OpcPackage.RelativeTarget(np, _notesMasterPart), false),
                new("rId2", OpcPackage.RT + "slide", OpcPackage.RelativeTarget(np, part), false),
            ]);
            rels.Add(new("rId2", OpcPackage.RT + "notesSlide", OpcPackage.RelativeTarget(part, np), false));
        }
        _pkg.SetRels(part, rels);
        // register in presentation.xml
        var rid = _pkg.AddRel(PresPart, OpcPackage.RT + "slide", part);
        var pres = _pkg.Xml(PresPart);
        var root = pres.Root!;
        var lst = root.Element(P + "sldIdLst");
        if (lst == null)
        {
            lst = new XElement(P + "sldIdLst");
            var after = root.Element(P + "handoutMasterIdLst") ?? root.Element(P + "notesMasterIdLst") ?? root.Element(P + "sldMasterIdLst")!;
            after.AddAfterSelf(lst);
        }
        var nextId = lst.Elements(P + "sldId").Select(e => (long)e.Attribute("id")!).DefaultIfEmpty(255).Max() + 1;
        lst.Add(new XElement(P + "sldId", new XAttribute("id", nextId), new XAttribute(R + "id", rid)));
        _pkg.SetXml(PresPart, pres);
    }

    public void Save(string path, string title = "")
    {
        if (!_templated && title != "") _pkg.SetXml("docProps/core.xml", PptxParts.Core(title), PptxParts.CtCore);
        _pkg.Save(path);
    }

    public static (List<string> issues, JsonObject layouts) Render(JsonObject deck, string? template, string outPath, string baseDir, string lang = "zh")
    {
        var r = new DeckRenderer(template, lang);
        r.Render(deck, baseDir);
        r.Save(outPath, deck.ObjOf("meta").Str("title"));
        return (r.Issues, r.LayoutSummary());
    }
}

/// <summary>Pixel size of PNG, JPEG, GIF and BMP files, read from their headers.</summary>
public static class ImageSize
{
    public static (int w, int h)? Read(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            var b = new byte[Math.Min(f.Length, 512 * 1024)];
            int n = f.Read(b, 0, b.Length);
            if (n > 24 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G')
                return (BE32(b, 16), BE32(b, 20));
            if (n > 10 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F')
                return (b[6] | b[7] << 8, b[8] | b[9] << 8);
            if (n > 26 && b[0] == 'B' && b[1] == 'M')
                return (BitConverter.ToInt32(b, 18), Math.Abs(BitConverter.ToInt32(b, 22)));
            if (n > 4 && b[0] == 0xFF && b[1] == 0xD8)
            {
                int i = 2;
                while (i + 9 < n)
                {
                    if (b[i] != 0xFF) { i++; continue; }
                    var marker = b[i + 1];
                    if (marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC))
                        return (b[i + 7] << 8 | b[i + 8], b[i + 5] << 8 | b[i + 6]);
                    int len = b[i + 2] << 8 | b[i + 3];
                    i += 2 + len;
                }
            }
        }
        catch (IOException) { }
        return null;
    }

    static int BE32(byte[] b, int o) => b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3];
}
