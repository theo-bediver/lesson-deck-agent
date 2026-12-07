namespace LessonDeck.Render;

/// <summary>XML for a clean built-in 16:9 presentation (used when the teacher has no template) and for notes masters.</summary>
public static class PptxParts
{
    public const string NsDecl =
        "xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" " +
        "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" " +
        "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\"";

    public const string CtPresentation = "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml";
    public const string CtSlide = "application/vnd.openxmlformats-officedocument.presentationml.slide+xml";
    public const string CtLayout = "application/vnd.openxmlformats-officedocument.presentationml.slideLayout+xml";
    public const string CtMaster = "application/vnd.openxmlformats-officedocument.presentationml.slideMaster+xml";
    public const string CtNotesSlide = "application/vnd.openxmlformats-officedocument.presentationml.notesSlide+xml";
    public const string CtNotesMaster = "application/vnd.openxmlformats-officedocument.presentationml.notesMaster+xml";
    public const string CtTheme = "application/vnd.openxmlformats-officedocument.theme+xml";
    public const string CtPresProps = "application/vnd.openxmlformats-officedocument.presentationml.presProps+xml";
    public const string CtViewProps = "application/vnd.openxmlformats-officedocument.presentationml.viewProps+xml";
    public const string CtTableStyles = "application/vnd.openxmlformats-officedocument.presentationml.tableStyles+xml";
    public const string CtCore = "application/vnd.openxmlformats-package.core-properties+xml";
    public const string CtApp = "application/vnd.openxmlformats-officedocument.extended-properties+xml";

    public static readonly Dictionary<string, string> DefaultColors = new()
    {
        ["dk1"] = "1D2E36", ["lt1"] = "FFFFFF", ["dk2"] = "2F4A55", ["lt2"] = "EEF3F5", ["accent1"] = "2F7F86",
        ["accent2"] = "C8484F", ["accent3"] = "E2A23B", ["accent4"] = "5B8DB8", ["accent5"] = "7A9E5A", ["accent6"] = "8A6FA8",
        ["hlink"] = "2F7F86", ["folHlink"] = "8A6FA8",
    };

    public const string CjkFont = "微软雅黑"; // Microsoft YaHei

    public static string Theme(string name, Dictionary<string, string> colors, string latin = "Microsoft YaHei", string ea = CjkFont)
    {
        string C(string k) => $"<a:{k}><a:srgbClr val=\"{colors[k]}\"/></a:{k}>";
        var scheme = string.Concat(new[] { "dk1", "lt1", "dk2", "lt2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink" }.Select(C));
        string Font(string tag) => $"<a:{tag}><a:latin typeface=\"{latin}\"/><a:ea typeface=\"{ea}\"/><a:cs typeface=\"\"/></a:{tag}>";
        const string solid = "<a:solidFill><a:schemeClr val=\"phClr\"/></a:solidFill>";
        string Ln(int w) => $"<a:ln w=\"{w}\" cap=\"flat\" cmpd=\"sng\" algn=\"ctr\">{solid}<a:prstDash val=\"solid\"/><a:miter lim=\"800000\"/></a:ln>";
        return $"""
            <a:theme xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" name="{name}">
            <a:themeElements>
            <a:clrScheme name="{name}">{scheme}</a:clrScheme>
            <a:fontScheme name="{name}">{Font("majorFont")}{Font("minorFont")}</a:fontScheme>
            <a:fmtScheme name="{name}">
            <a:fillStyleLst>{solid}{solid}{solid}</a:fillStyleLst>
            <a:lnStyleLst>{Ln(9525)}{Ln(19050)}{Ln(28575)}</a:lnStyleLst>
            <a:effectStyleLst><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle><a:effectStyle><a:effectLst/></a:effectStyle></a:effectStyleLst>
            <a:bgFillStyleLst>{solid}{solid}{solid}</a:bgFillStyleLst>
            </a:fmtScheme>
            </a:themeElements>
            <a:objectDefaults/>
            <a:extraClrSchemeLst/>
            </a:theme>
            """;
    }

    const string GrpSpPr =
        "<p:nvGrpSpPr><p:cNvPr id=\"1\" name=\"\"/><p:cNvGrpSpPr/><p:nvPr/></p:nvGrpSpPr>" +
        "<p:grpSpPr><a:xfrm><a:off x=\"0\" y=\"0\"/><a:ext cx=\"0\" cy=\"0\"/><a:chOff x=\"0\" y=\"0\"/><a:chExt cx=\"0\" cy=\"0\"/></a:xfrm></p:grpSpPr>";

    public static string SpTreeStart => "<p:spTree>" + GrpSpPr;

    public const string ClrMap =
        "<p:clrMap bg1=\"lt1\" tx1=\"dk1\" bg2=\"lt2\" tx2=\"dk2\" accent1=\"accent1\" accent2=\"accent2\" accent3=\"accent3\" " +
        "accent4=\"accent4\" accent5=\"accent5\" accent6=\"accent6\" hlink=\"hlink\" folHlink=\"folHlink\"/>";

    static string Ph(int id, string name, string ph, long x, long y, long cx, long cy, string body = "") =>
        $"<p:sp><p:nvSpPr><p:cNvPr id=\"{id}\" name=\"{name}\"/><p:cNvSpPr><a:spLocks noGrp=\"1\"/></p:cNvSpPr><p:nvPr>{ph}</p:nvPr></p:nvSpPr>" +
        $"<p:spPr><a:xfrm><a:off x=\"{x}\" y=\"{y}\"/><a:ext cx=\"{cx}\" cy=\"{cy}\"/></a:xfrm><a:prstGeom prst=\"rect\"><a:avLst/></a:prstGeom></p:spPr>" +
        $"<p:txBody><a:bodyPr/><a:lstStyle/><a:p>{body}<a:endParaRPr lang=\"zh-CN\"/></a:p></p:txBody></p:sp>";

    static string Lvl(int n, int sz, bool bullet) =>
        $"<a:lvl{n}pPr marL=\"{(bullet ? 342900 + (n - 1) * 457200 : 0)}\" indent=\"{(bullet ? -342900 : 0)}\" algn=\"l\">" +
        "<a:spcBef><a:spcPts val=\"600\"/></a:spcBef>" +
        (bullet ? "<a:buFont typeface=\"Arial\"/><a:buChar char=\"•\"/>" : "<a:buNone/>") +
        $"<a:defRPr sz=\"{sz}\"><a:solidFill><a:schemeClr val=\"tx1\"/></a:solidFill><a:latin typeface=\"+mn-lt\"/><a:ea typeface=\"+mn-ea\"/><a:cs typeface=\"+mn-cs\"/></a:defRPr></a:lvl{n}pPr>";

    public static string Master(IEnumerable<string> layoutRelIds) => $"""
        <p:sldMaster {NsDecl}>
        <p:cSld><p:bg><p:bgRef idx="1001"><a:schemeClr val="bg1"/></p:bgRef></p:bg>{SpTreeStart}
        {Ph(2, "Title Placeholder 1", "<p:ph type=\"title\"/>", 548640, 365760, 11094720, 1188720)}
        {Ph(3, "Text Placeholder 2", "<p:ph type=\"body\" idx=\"1\"/>", 548640, 1737360, 11094720, 4389120)}
        </p:spTree></p:cSld>
        {ClrMap}
        <p:sldLayoutIdLst>{string.Concat(layoutRelIds.Select((r, i) => $"<p:sldLayoutId id=\"{2147483649L + i}\" r:id=\"{r}\"/>"))}</p:sldLayoutIdLst>
        <p:txStyles>
        <p:titleStyle><a:lvl1pPr algn="l"><a:defRPr sz="3600" b="1"><a:solidFill><a:schemeClr val="tx1"/></a:solidFill><a:latin typeface="+mj-lt"/><a:ea typeface="+mj-ea"/><a:cs typeface="+mj-cs"/></a:defRPr></a:lvl1pPr></p:titleStyle>
        <p:bodyStyle>{Lvl(1, 2800, true)}{Lvl(2, 2400, true)}{Lvl(3, 2000, true)}</p:bodyStyle>
        <p:otherStyle>{Lvl(1, 1800, false)}</p:otherStyle>
        </p:txStyles>
        </p:sldMaster>
        """;

    public static string Layout(string name, string type, string shapes) => $"""
        <p:sldLayout {NsDecl} type="{type}" preserve="1">
        <p:cSld name="{name}">{SpTreeStart}{shapes}</p:spTree></p:cSld>
        <p:clrMapOvr><a:masterClrMapping/></p:clrMapOvr>
        </p:sldLayout>
        """;

    public static (string name, string type, string shapes)[] Layouts =>
    [
        ("Title Slide", "title",
            Ph(2, "Title 1", "<p:ph type=\"ctrTitle\"/>", 914400, 2130425, 10363200, 1470025) +
            Ph(3, "Subtitle 2", "<p:ph type=\"subTitle\" idx=\"1\"/>", 1828800, 3886200, 8534400, 1752600)),
        ("Title and Content", "obj",
            Ph(2, "Title 1", "<p:ph type=\"title\"/>", 548640, 365760, 11094720, 1188720) +
            Ph(3, "Content Placeholder 2", "<p:ph idx=\"1\"/>", 548640, 1737360, 11094720, 4389120)),
        ("Blank", "blank", ""),
    ];

    public static string NotesMaster(long slideW, long slideH)
    {
        // slide image on the top half of a portrait page, notes below
        long pw = 6858000, ph = 9144000, iw = 5486400, ih = iw * slideH / Math.Max(1, slideW);
        return $"""
            <p:notesMaster {NsDecl}>
            <p:cSld><p:bg><p:bgRef idx="1001"><a:schemeClr val="bg1"/></p:bgRef></p:bg>{SpTreeStart}
            <p:sp><p:nvSpPr><p:cNvPr id="2" name="Slide Image Placeholder 1"/><p:cNvSpPr><a:spLocks noGrp="1" noRot="1" noChangeAspect="1"/></p:cNvSpPr><p:nvPr><p:ph type="sldImg" idx="2"/></p:nvPr></p:nvSpPr><p:spPr><a:xfrm><a:off x="{(pw - iw) / 2}" y="685800"/><a:ext cx="{iw}" cy="{ih}"/></a:xfrm><a:prstGeom prst="rect"><a:avLst/></a:prstGeom><a:noFill/><a:ln w="12700"><a:solidFill><a:prstClr val="black"/></a:solidFill></a:ln></p:spPr></p:sp>
            {Ph(3, "Notes Placeholder 2", "<p:ph type=\"body\" sz=\"quarter\" idx=\"3\"/>", 685800, 685800 + ih + 228600, pw - 1371600, ph - 685800 - ih - 228600 - 685800)}
            </p:spTree></p:cSld>
            {ClrMap}
            <p:notesStyle><a:lvl1pPr marL="0" algn="l"><a:defRPr sz="1400"><a:solidFill><a:schemeClr val="tx1"/></a:solidFill><a:latin typeface="+mn-lt"/><a:ea typeface="+mn-ea"/><a:cs typeface="+mn-cs"/></a:defRPr></a:lvl1pPr></p:notesStyle>
            </p:notesMaster>
            """;
    }

    public const string PresProps = "<p:presentationPr " + NsDecl + "/>";
    public const string ViewProps = "<p:viewPr " + NsDecl + "><p:gridSpacing cx=\"76200\" cy=\"76200\"/></p:viewPr>";
    public const string TableStyles = "<a:tblStyleLst xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" def=\"{5C22544A-7EE6-4342-B048-85BDC9FD1C3A}\"/>";

    public static string Core(string title) => $"""
        <cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcterms="http://purl.org/dc/terms/" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
        <dc:title>{Xml.Esc(title)}</dc:title><dc:creator>Lesson Deck Agent</dc:creator>
        <dcterms:created xsi:type="dcterms:W3CDTF">{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</dcterms:created>
        <dcterms:modified xsi:type="dcterms:W3CDTF">{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</dcterms:modified>
        </cp:coreProperties>
        """;

    /// <summary>A new empty presentation package: one master, three layouts, a theme, a notes master.</summary>
    public static OpcPackage BuiltIn(long w = 12192000, long h = 6858000)
    {
        var pkg = OpcPackage.Empty();
        const string pres = "ppt/presentation.xml", master = "ppt/slideMasters/slideMaster1.xml";
        pkg.SetXml("docProps/core.xml", Core("Lesson"), CtCore);
        pkg.SetRels("", [new("rId1", OpcPackage.RT + "officeDocument", pres, false),
            new("rId2", "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties", "docProps/core.xml", false)]);
        pkg.SetXml("ppt/theme/theme1.xml", Theme("Lesson Deck", DefaultColors), CtTheme);
        pkg.SetXml("ppt/theme/theme2.xml", Theme("Notes", DefaultColors), CtTheme);
        var layoutRels = new List<OpcPackage.Rel>();
        int i = 0;
        foreach (var (name, type, shapes) in Layouts)
        {
            i++;
            var lp = $"ppt/slideLayouts/slideLayout{i}.xml";
            pkg.SetXml(lp, Layout(name, type, shapes), CtLayout);
            pkg.SetRels(lp, [new("rId1", OpcPackage.RT + "slideMaster", "../slideMasters/slideMaster1.xml", false)]);
            layoutRels.Add(new($"rId{i}", OpcPackage.RT + "slideLayout", $"../slideLayouts/slideLayout{i}.xml", false));
        }
        layoutRels.Add(new($"rId{i + 1}", OpcPackage.RT + "theme", "../theme/theme1.xml", false));
        pkg.SetXml(master, Master(layoutRels.Take(i).Select(r => r.Id)), CtMaster);
        pkg.SetRels(master, layoutRels);
        pkg.SetXml("ppt/notesMasters/notesMaster1.xml", NotesMaster(w, h), CtNotesMaster);
        pkg.SetRels("ppt/notesMasters/notesMaster1.xml", [new("rId1", OpcPackage.RT + "theme", "../theme/theme2.xml", false)]);
        pkg.SetXml("ppt/presProps.xml", PresProps, CtPresProps);
        pkg.SetXml("ppt/viewProps.xml", ViewProps, CtViewProps);
        pkg.SetXml("ppt/tableStyles.xml", TableStyles, CtTableStyles);
        pkg.SetXml(pres, $"""
            <p:presentation {NsDecl} saveSubsetFonts="1">
            <p:sldMasterIdLst><p:sldMasterId id="2147483648" r:id="rId1"/></p:sldMasterIdLst>
            <p:notesMasterIdLst><p:notesMasterId r:id="rId2"/></p:notesMasterIdLst>
            <p:sldSz cx="{w}" cy="{h}"/><p:notesSz cx="6858000" cy="9144000"/>
            </p:presentation>
            """, CtPresentation);
        pkg.SetRels(pres, [
            new("rId1", OpcPackage.RT + "slideMaster", "slideMasters/slideMaster1.xml", false),
            new("rId2", OpcPackage.RT + "notesMaster", "notesMasters/notesMaster1.xml", false),
            new("rId3", OpcPackage.RT + "presProps", "presProps.xml", false),
            new("rId4", OpcPackage.RT + "viewProps", "viewProps.xml", false),
            new("rId5", OpcPackage.RT + "theme", "theme/theme1.xml", false),
            new("rId6", OpcPackage.RT + "tableStyles", "tableStyles.xml", false),
        ]);
        return pkg;
    }
}

public static class Xml
{
    public static string Esc(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s)
        {
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"': sb.Append("&quot;"); break;
                default:
                    // drop characters XML 1.0 does not allow (models sometimes emit control characters)
                    if (c >= 0x20 || c is '\t' or '\n' or '\r') sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }
}
