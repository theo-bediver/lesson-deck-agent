using System.Text;
using System.Text.Json.Nodes;

namespace LessonDeck.Render;

/// <summary>One-page lesson flow card (.docx, A4 landscape, printable).</summary>
public static class FlowCard
{
    const string Font = "微软雅黑"; // Microsoft YaHei, also covers Latin text
    const string Teal = "228293", Red = "B93B45", Mute = "6B7B82";

    static string Run(string text, double size = 9.5, bool bold = false, string? color = null) =>
        "<w:r><w:rPr>" +
        $"<w:rFonts w:ascii=\"{Font}\" w:hAnsi=\"{Font}\" w:eastAsia=\"{Font}\" w:cs=\"{Font}\"/>" +
        (bold ? "<w:b/>" : "") + (color != null ? $"<w:color w:val=\"{color}\"/>" : "") +
        $"<w:sz w:val=\"{(int)Math.Round(size * 2)}\"/><w:szCs w:val=\"{(int)Math.Round(size * 2)}\"/>" +
        $"</w:rPr><w:t xml:space=\"preserve\">{Xml.Esc(text)}</w:t></w:r>";

    static string Para(string runs, int after = 80) => $"<w:p><w:pPr><w:spacing w:after=\"{after}\"/></w:pPr>{runs}</w:p>";

    static int Cm(double cm) => (int)Math.Round(cm * 567); // twips

    public static void Render(JsonObject deck, string outPath, string lang = "zh")
    {
        var meta = deck.ObjOf("meta");
        var slides = deck.ArrOf("slides").OfType<JsonObject>().ToList();
        var body = new StringBuilder();
        var title = meta.Has("title") ? meta.Str("title") : I18n.T("deck_default", lang);
        body.Append(Para(Run(I18n.T("card_title", lang, ("title", title)), 16, true, Teal), 120));
        var info = string.Join("  ", new[] { meta.Str("subject"), meta.Str("grade") }.Where(x => x != ""));
        var total = slides.Sum(s => s.Dbl("minutes") ?? 0);
        body.Append(Para(Run((info != "" ? info + "  " : "") + I18n.T("card_meta", lang, ("n", slides.Count), ("m", J.Num(total))), 9.5, false, Mute)));
        if (meta.Has("storyline"))
            body.Append(Para(Run(I18n.T("card_story", lang), 10, true, Red) + Run(meta.Str("storyline"), 10), 160));

        var heads = I18n.T("card_heads", lang).Split('|');
        int[] widths = [Cm(1.0), Cm(4.0), Cm(1.2), Cm(5.0), Cm(7.5), Cm(7.6)];
        body.Append("<w:tbl><w:tblPr><w:tblW w:w=\"0\" w:type=\"auto\"/><w:jc w:val=\"center\"/><w:tblBorders>");
        foreach (var side in new[] { "top", "left", "bottom", "right", "insideH", "insideV" })
            body.Append($"<w:{side} w:val=\"single\" w:sz=\"4\" w:space=\"0\" w:color=\"B9C6CB\"/>");
        body.Append("</w:tblBorders><w:tblLayout w:type=\"fixed\"/><w:tblCellMar><w:left w:w=\"80\" w:type=\"dxa\"/><w:right w:w=\"80\" w:type=\"dxa\"/></w:tblCellMar></w:tblPr>");
        body.Append("<w:tblGrid>" + string.Concat(widths.Select(w => $"<w:gridCol w:w=\"{w}\"/>")) + "</w:tblGrid>");

        void Row(IList<string> cells, bool head)
        {
            body.Append("<w:tr>" + (head ? "<w:trPr><w:tblHeader/></w:trPr>" : "<w:trPr><w:cantSplit/></w:trPr>"));
            for (int k = 0; k < cells.Count; k++)
            {
                body.Append($"<w:tc><w:tcPr><w:tcW w:w=\"{widths[k]}\" w:type=\"dxa\"/>");
                if (head) body.Append($"<w:shd w:val=\"clear\" w:color=\"auto\" w:fill=\"{Teal}\"/>");
                body.Append("<w:vAlign w:val=\"center\"/></w:tcPr>");
                body.Append($"<w:p><w:pPr><w:spacing w:before=\"40\" w:after=\"40\"/></w:pPr>{Run(cells[k], head ? 9.5 : 9, head || k == 1, head ? "FFFFFF" : null)}</w:p></w:tc>");
            }
            body.Append("</w:tr>");
        }

        Row(heads, true);
        for (int i = 0; i < slides.Count; i++)
        {
            var s = slides[i];
            var mins = s.Dbl("minutes");
            var tr = s.Str("transition").Trim('“', '”', '"');
            Row([(i + 1).ToString(), s.Str("title"), mins is double m ? J.Num(m) + "′" : "—",
                s.Has("activity") ? s.Str("activity") : "—", s.Has("key_point") ? s.Str("key_point") : "—",
                tr != "" ? "“" + tr + "”" : "—"], false);
        }
        body.Append("</w:tbl>");
        body.Append("<w:p/>");
        body.Append($"<w:sectPr><w:pgSz w:w=\"{Cm(29.7)}\" w:h=\"{Cm(21.0)}\" w:orient=\"landscape\"/>" +
                    $"<w:pgMar w:top=\"{Cm(1.4)}\" w:right=\"{Cm(1.6)}\" w:bottom=\"{Cm(1.4)}\" w:left=\"{Cm(1.6)}\" w:header=\"708\" w:footer=\"708\" w:gutter=\"0\"/></w:sectPr>");

        var pkg = OpcPackage.Empty();
        const string W = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"";
        pkg.SetXml("word/document.xml", $"<w:document {W}><w:body>{body}</w:body></w:document>",
            "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml");
        pkg.SetXml("word/styles.xml", $"""
            <w:styles {W}>
            <w:docDefaults><w:rPrDefault><w:rPr><w:rFonts w:ascii="{Font}" w:hAnsi="{Font}" w:eastAsia="{Font}" w:cs="{Font}"/><w:sz w:val="19"/><w:szCs w:val="19"/><w:lang w:val="en-US" w:eastAsia="zh-CN"/></w:rPr></w:rPrDefault>
            <w:pPrDefault><w:pPr><w:spacing w:after="80" w:line="264" w:lineRule="auto"/></w:pPr></w:pPrDefault></w:docDefaults>
            <w:style w:type="paragraph" w:default="1" w:styleId="Normal"><w:name w:val="Normal"/><w:qFormat/></w:style>
            <w:style w:type="table" w:default="1" w:styleId="TableNormal"><w:name w:val="Normal Table"/><w:tblPr><w:tblInd w:w="0" w:type="dxa"/><w:tblCellMar><w:top w:w="0" w:type="dxa"/><w:left w:w="108" w:type="dxa"/><w:bottom w:w="0" w:type="dxa"/><w:right w:w="108" w:type="dxa"/></w:tblCellMar></w:tblPr></w:style>
            </w:styles>
            """, "application/vnd.openxmlformats-officedocument.wordprocessingml.styles+xml");
        pkg.SetRels("word/document.xml", [new("rId1", OpcPackage.RT + "styles", "styles.xml", false)]);
        pkg.SetXml("docProps/core.xml", PptxParts.Core(I18n.T("card_title", lang, ("title", title))), PptxParts.CtCore);
        pkg.SetRels("", [
            new("rId1", OpcPackage.RT + "officeDocument", "word/document.xml", false),
            new("rId2", "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties", "docProps/core.xml", false),
        ]);
        pkg.Save(outPath);
    }
}
