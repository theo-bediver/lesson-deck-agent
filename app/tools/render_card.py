"""一页纸讲课流程卡（.docx，横向 A4，可打印）。"""
from __future__ import annotations

from pathlib import Path

from docx import Document
from docx.enum.section import WD_ORIENT
from docx.enum.table import WD_TABLE_ALIGNMENT
from docx.oxml import OxmlElement
from docx.oxml.ns import qn
from docx.shared import Cm, Pt, RGBColor

FONT = "微软雅黑"
TEAL, RED, MUTE = RGBColor(0x22, 0x82, 0x93), RGBColor(0xB9, 0x3B, 0x45), RGBColor(0x6B, 0x7B, 0x82)


def _run(p, text, size=9.5, bold=False, color=None):
    r = p.add_run(text)
    r.font.size = Pt(size)
    r.font.bold = bold
    r.font.name = FONT
    r._element.get_or_add_rPr().get_or_add_rFonts().set(qn("w:eastAsia"), FONT)
    if color is not None:
        r.font.color.rgb = color
    return r


def _shade(cell, hex_fill):
    tcpr = cell._tc.get_or_add_tcPr()
    shd = OxmlElement("w:shd")
    shd.set(qn("w:val"), "clear")
    shd.set(qn("w:color"), "auto")
    shd.set(qn("w:fill"), hex_fill)
    tcpr.append(shd)


def render_card(deck: dict, out: Path) -> None:
    meta = deck.get("meta", {})
    slides = deck.get("slides", [])
    doc = Document()
    sec = doc.sections[0]
    sec.orientation = WD_ORIENT.LANDSCAPE
    sec.page_width, sec.page_height = Cm(29.7), Cm(21.0)
    for side in ("left_margin", "right_margin"):
        setattr(sec, side, Cm(1.6))
    sec.top_margin = sec.bottom_margin = Cm(1.4)

    p = doc.add_paragraph()
    _run(p, f"{meta.get('title', '课件')}　讲课流程卡", 16, True, TEAL)
    info = "　".join(x for x in [meta.get("subject", ""), meta.get("grade", "")] if x)
    total = sum(float(s.get("minutes") or 0) for s in slides)
    p = doc.add_paragraph()
    _run(p, (info + "　" if info else "") + f"共 {len(slides)} 页，约 {total:g} 分钟", 9.5, color=MUTE)
    if meta.get("storyline"):
        p = doc.add_paragraph()
        _run(p, "一条主线：", 10, True, RED)
        _run(p, meta["storyline"], 10)

    heads = ["页", "环节", "时间", "学生做什么", "老师要讲清楚的一句话", "过渡语（接下一页）"]
    widths = [Cm(1.0), Cm(4.0), Cm(1.2), Cm(5.0), Cm(7.5), Cm(7.6)]
    t = doc.add_table(rows=1, cols=len(heads))
    t.style = "Table Grid"
    t.alignment = WD_TABLE_ALIGNMENT.CENTER
    for i, h in enumerate(heads):
        c = t.rows[0].cells[i]
        c.width = widths[i]
        _shade(c, "228293")
        _run(c.paragraphs[0], h, 9.5, True, RGBColor(0xFF, 0xFF, 0xFF))
    for i, s in enumerate(slides):
        row = t.add_row().cells
        vals = [str(i + 1), s.get("title", ""), f"{s['minutes']:g}′" if isinstance(s.get("minutes"), (int, float)) else "—",
                s.get("activity", "") or "—", s.get("key_point", "") or "—",
                ("“" + s["transition"].strip("“”\"") + "”") if s.get("transition") else "—"]
        for k, v in enumerate(vals):
            row[k].width = widths[k]
            _run(row[k].paragraphs[0], v, 9, bold=(k == 1))
    doc.save(str(out))
