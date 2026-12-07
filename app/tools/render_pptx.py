"""Render a deck draft to .pptx.

- With a template: keep its masters, backgrounds, theme colours and fonts; drop the template's own slides;
  put titles into the template's title placeholders when it has them; draw body content as text boxes and
  shapes in theme colours.
- Without a template: use a built-in clean 16:9 theme.
Font sizes are computed so text fits; anything that cannot fit is reported so the model can split the slide.
"""
from __future__ import annotations

import copy
import math
import re
from pathlib import Path

from lxml import etree
from pptx import Presentation
from pptx.dml.color import RGBColor
from pptx.enum.dml import MSO_THEME_COLOR
from pptx.enum.shapes import MSO_SHAPE, PP_PLACEHOLDER
from pptx.enum.text import MSO_ANCHOR, PP_ALIGN
from pptx.opc.constants import RELATIONSHIP_TYPE as RT
from pptx.oxml.ns import qn
from pptx.util import Emu, Inches, Pt

from ..i18n import t
from .spec import notes_text, width

TITLE_TYPES = {PP_PLACEHOLDER.TITLE, PP_PLACEHOLDER.CENTER_TITLE}
BODY_TYPES = {PP_PLACEHOLDER.BODY, PP_PLACEHOLDER.OBJECT}
A1, A2, A3 = MSO_THEME_COLOR.ACCENT_1, MSO_THEME_COLOR.ACCENT_2, MSO_THEME_COLOR.ACCENT_3
TX1, BG1 = MSO_THEME_COLOR.TEXT_1, MSO_THEME_COLOR.BACKGROUND_1
CJK_FONT = "微软雅黑"  # Microsoft YaHei

DEFAULT_THEME = {"dk1": "1D2E36", "lt1": "FFFFFF", "dk2": "2F4A55", "lt2": "EEF3F5", "accent1": "2F7F86",
                 "accent2": "C8484F", "accent3": "E2A23B", "accent4": "5B8DB8", "accent5": "7A9E5A", "accent6": "8A6FA8"}


def ph_type(ph):
    try:
        return ph.placeholder_format.type
    except ValueError:
        return None


# ---------------- theme ----------------
def theme_part(prs):
    return prs.slide_master.part.part_related_by(RT.THEME)


def read_theme(prs) -> dict:
    try:
        xml = theme_part(prs).blob.decode("utf-8", "ignore")
    except Exception:  # noqa: BLE001
        return {}
    colors = {}
    for name in DEFAULT_THEME:
        m = re.search(rf"<a:{name}>\s*<a:(?:srgbClr val|sysClr[^>]*lastClr)=\"([0-9A-Fa-f]{{6}})\"", xml)
        if m:
            colors[name] = m.group(1).upper()
    fonts = {}
    for kind in ("majorFont", "minorFont"):
        m = re.search(rf"<a:{kind}>.*?<a:latin typeface=\"([^\"]*)\".*?<a:ea typeface=\"([^\"]*)\"", xml, re.S)
        if m:
            fonts[kind] = {"latin": m.group(1), "ea": m.group(2)}
    return {"colors": colors, "fonts": fonts}


def apply_default_theme(prs) -> None:
    part = theme_part(prs)
    xml = part.blob.decode("utf-8")
    for name, val in DEFAULT_THEME.items():
        xml = re.sub(rf"(<a:{name}>\s*)<a:(srgbClr|sysClr)[^>]*/>", rf'\1<a:srgbClr val="{val}"/>', xml)
    xml = re.sub(r'(<a:(?:majorFont|minorFont)>\s*<a:latin typeface=")[^"]*(")', r"\1Microsoft YaHei\2", xml)
    xml = re.sub(r'(<a:(?:majorFont|minorFont)>.*?<a:ea typeface=")[^"]*(")', rf"\g<1>{CJK_FONT}\2", xml, flags=re.S)
    part._blob = xml.encode("utf-8")


# ---------------- text helpers ----------------
def fit_pt(paras: list[str], w_emu: int, h_emu: int, max_pt: float, min_pt: float, gap_pt: float = 6) -> tuple[float, bool]:
    """Largest font size at which all paragraphs fit. Returns (size, fits)."""
    w_pt, h_pt = w_emu / 12700 - 14, h_emu / 12700 - 10
    pt = max_pt
    while pt >= min_pt:
        cap = max(1.0, w_pt / pt)
        lines = sum(max(1, math.ceil(width(p) / cap)) for p in paras)
        if lines * pt * 1.3 + gap_pt * max(0, len(paras) - 1) <= h_pt:
            return pt, True
        pt -= 1
    return min_pt, False


def set_ea_font(run, font: str | None = None) -> None:
    """Set the font only for the built-in theme; with a template, inherit the theme fonts."""
    if not font:
        return
    rpr = run._r.get_or_add_rPr()
    for tag in ("a:latin", "a:ea"):
        el = rpr.find(qn(tag))
        if el is None:
            el = etree.SubElement(rpr, qn(tag))
        el.set("typeface", font)


def style_run(run, size=None, bold=None, color=None, font=None):
    f = run.font
    if size:
        f.size = Pt(size)
    if bold is not None:
        f.bold = bold
    if color is not None:
        if isinstance(color, str):
            f.color.rgb = RGBColor.from_string(color)
        else:
            f.color.theme_color = color
    set_ea_font(run, font)


def bullet(p, char="•"):
    ppr = p._p.get_or_add_pPr()
    ppr.set("marL", "342900")
    ppr.set("indent", "-342900")
    for tag in ("a:buNone", "a:buChar", "a:buAutoNum"):
        for el in ppr.findall(qn(tag)):
            ppr.remove(el)
    bf = etree.SubElement(ppr, qn("a:buFont"))
    bf.set("typeface", "Arial")
    bc = etree.SubElement(ppr, qn("a:buChar"))
    bc.set("char", char)


class Renderer:
    def __init__(self, template: Path | None, lang: str = "zh"):
        self.lang = lang
        self.issues: list[str] = []
        self.templated = bool(template)
        if template:
            self.prs = Presentation(str(template))
            self._clear_slides()
        else:
            self.prs = Presentation()
            self.prs.slide_width, self.prs.slide_height = Inches(13.333), Inches(7.5)
            apply_default_theme(self.prs)
        self.font = None if self.templated else CJK_FONT
        self.W, self.H = self.prs.slide_width, self.prs.slide_height
        self.M = int(self.W * 0.045)  # side margin
        self._pick_layouts()

    # ---- template handling ----
    def _clear_slides(self):
        lst = self.prs.slides._sldIdLst
        for sid in list(lst):
            self.prs.part.drop_rel(sid.rId)
            lst.remove(sid)

    def _pick_layouts(self):
        lays = list(self.prs.slide_layouts)
        info = []
        for lay in lays:
            types = [ph_type(p) for p in lay.placeholders]
            info.append((lay, types, lay.name.lower()))
        blank = min(info, key=lambda x: len(x[1]))[0]
        self.lay_title = next((l for l, t, _ in info if PP_PLACEHOLDER.CENTER_TITLE in t), None) or lays[0]
        self.lay_section = next((l for l, t, n in info if ("section" in n or "节" in n) and any(x in TITLE_TYPES for x in t)), None) or self.lay_title
        title_only = [l for l, t, _ in info if PP_PLACEHOLDER.TITLE in t and not any(x in BODY_TYPES for x in t)]
        with_title = [l for l, t, _ in info if PP_PLACEHOLDER.TITLE in t]
        self.lay_body = (title_only or with_title or [blank])[0]
        if not self.templated:  # built-in theme: blank layout everywhere, we draw everything
            self.lay_title = self.lay_section = self.lay_body = blank

    def layout_summary(self) -> dict:
        return {"cover": self.lay_title.name, "section": self.lay_section.name, "content": self.lay_body.name}

    # ---- drawing primitives ----
    def new_slide(self, kind: str):
        lay = {"title": self.lay_title, "section": self.lay_section}.get(kind, self.lay_body)
        slide = self.prs.slides.add_slide(lay)
        keep = TITLE_TYPES | ({PP_PLACEHOLDER.SUBTITLE} if kind in ("title", "section") else set())
        if kind == "section" and self.lay_section is not self.lay_title:
            keep |= BODY_TYPES
        for ph in list(slide.placeholders):
            if ph_type(ph) not in keep:
                ph._element.getparent().remove(ph._element)
        if not self.templated:
            if kind in ("title", "section"):
                slide.background.fill.solid()
                slide.background.fill.fore_color.theme_color = A1
            else:
                slide.background.fill.solid()
                slide.background.fill.fore_color.rgb = RGBColor(0xFF, 0xFF, 0xFF)
        return slide

    def text(self, slide, x, y, w, h, paras, size, *, bold=False, color=TX1, align=PP_ALIGN.LEFT,
             anchor=MSO_ANCHOR.TOP, bullets=False, min_size=14, where=""):
        paras = [p for p in paras if str(p).strip()]
        pt, ok = fit_pt([str(p) for p in paras], w, h, size, min_size)
        if not ok:
            self.issues.append(f"{where}: too much text even at the minimum font size; shorten it or split the slide.")
        tb = slide.shapes.add_textbox(Emu(x), Emu(y), Emu(w), Emu(h))
        tf = tb.text_frame
        tf.word_wrap = True
        tf.vertical_anchor = anchor
        tf.margin_left = tf.margin_right = Emu(45720)
        for i, ptxt in enumerate(paras):
            p = tf.paragraphs[0] if i == 0 else tf.add_paragraph()
            p.alignment = align
            p.space_after = Pt(6)
            r = p.add_run()
            r.text = str(ptxt)
            style_run(r, pt, bold, color, self.font)
            if bullets:
                bullet(p)
        return tb

    def box(self, slide, x, y, w, h, fill=A1, brightness=0.0, shape=MSO_SHAPE.ROUNDED_RECTANGLE, line=False):
        sp = slide.shapes.add_shape(shape, Emu(x), Emu(y), Emu(w), Emu(h))
        if shape == MSO_SHAPE.ROUNDED_RECTANGLE:
            sp.adjustments[0] = 0.12
        sp.fill.solid()
        sp.fill.fore_color.theme_color = fill
        if brightness:
            sp.fill.fore_color.brightness = brightness
        if line:
            sp.line.color.theme_color = fill
        else:
            sp.line.fill.background()
        sp.shadow.inherit = False
        sp.text_frame.text = ""
        return sp

    def shape_text(self, sp, txt, size, color=BG1, bold=True, align=PP_ALIGN.CENTER):
        tf = sp.text_frame
        tf.word_wrap = True
        tf.vertical_anchor = MSO_ANCHOR.MIDDLE
        p = tf.paragraphs[0]
        p.alignment = align
        r = p.add_run()
        r.text = txt
        style_run(r, size, bold, color, self.font)

    def title(self, slide, txt, kind="body", sub=None) -> int:
        """Write the title; return the y where the body area starts."""
        tph = next((p for p in slide.placeholders if ph_type(p) in TITLE_TYPES), None)
        if tph is not None:
            tph.text_frame.text = txt
            pt, ok = fit_pt([txt], tph.width, tph.height, 40 if kind != "body" else 32, 20)
            for r in tph.text_frame.paragraphs[0].runs:
                if not ok or width(txt) > 14:
                    r.font.size = Pt(pt)
                set_ea_font(r, self.font)
            if sub is not None:
                sph = next((p for p in slide.placeholders if ph_type(p) in ({PP_PLACEHOLDER.SUBTITLE} | BODY_TYPES)), None)
                if sph is not None:
                    sph.text_frame.text = sub
                elif sub:
                    self.text(slide, tph.left, tph.top + tph.height, tph.width, int(self.H * 0.12), [sub], 22, color=TX1, where="subtitle")
            bottom = tph.top + tph.height
            return bottom + Inches(0.2) if bottom < self.H * 0.4 else Inches(1.5)
        # no title placeholder: draw it ourselves
        if kind in ("title", "section"):
            col = BG1 if not self.templated else TX1
            self.text(slide, self.M, int(self.H * 0.3), self.W - 2 * self.M, int(self.H * 0.22), [txt], 44 if kind == "title" else 38,
                      bold=True, color=col, align=PP_ALIGN.CENTER, anchor=MSO_ANCHOR.BOTTOM, min_size=24, where="title")
            if sub:
                self.text(slide, self.M, int(self.H * 0.55), self.W - 2 * self.M, int(self.H * 0.15), [sub], 22, color=col,
                          align=PP_ALIGN.CENTER, where="subtitle")
            return int(self.H * 0.7)
        self.text(slide, self.M, Inches(0.4), self.W - 2 * self.M, Inches(0.9), [txt], 32, bold=True,
                  color=A1 if not self.templated else TX1, anchor=MSO_ANCHOR.MIDDLE, min_size=22, where="title")
        return Inches(1.5)

    def footer(self, slide, n):
        if not self.templated:
            self.text(slide, self.W - self.M - Inches(1), self.H - Inches(0.55), Inches(1), Inches(0.45), [str(n)], 12, min_size=10,
                      color=MSO_THEME_COLOR.TEXT_2, align=PP_ALIGN.RIGHT)

    # ---- slide types ----
    def render(self, deck: dict, base_dir: Path) -> None:
        for i, s in enumerate(deck.get("slides", [])):
            t = s.get("type")
            where = f"Slide {i + 1}"
            if t in ("title", "section"):
                slide = self.new_slide(t)
                self.title(slide, s.get("title", ""), t, s.get("subtitle", ""))
            else:
                slide = self.new_slide("body")
                top = self.title(slide, s.get("title", ""))
                area = (self.M, top, self.W - 2 * self.M, self.H - top - Inches(0.55))
                getattr(self, "r_" + t)(slide, s, area, where, base_dir)
                self.footer(slide, i + 1)
            notes = notes_text(s, self.lang)
            if notes:
                slide.notes_slide.notes_text_frame.text = notes

    def r_bullets(self, slide, s, area, where, base):
        x, y, w, h = area
        emph = s.get("emphasis")
        if emph:
            h -= Inches(1.0)
        img = s.get("image")
        tw = w
        if img:
            p = (base / img) if not Path(img).is_absolute() else Path(img)
            if p.exists():
                tw = int(w * 0.56)
                self._picture(slide, p, x + tw + Inches(0.3), y, w - tw - Inches(0.3), h)
            else:
                self.issues.append(f"{where}: image {img} not found, skipped.")
        bl = s.get("bullets", [])
        self.text(slide, x, y, tw, h, bl, 32 if len(bl) <= 4 else 28, bullets=True, min_size=16, where=where,
                  anchor=MSO_ANCHOR.MIDDLE if len(bl) <= 3 else MSO_ANCHOR.TOP)
        if emph:
            b = self.box(slide, x, y + h + Inches(0.15), w, Inches(0.8), A2, 0.8)
            self.shape_text(b, emph, 20, color=A2)

    def _picture(self, slide, path, x, y, w, h):
        pic = slide.shapes.add_picture(str(path), Emu(x), Emu(y))
        r = min(w / pic.width, h / pic.height)
        pic.width, pic.height = int(pic.width * r), int(pic.height * r)
        pic.left, pic.top = int(x + (w - pic.width) / 2), int(y + (h - pic.height) / 2)

    def r_two_column(self, slide, s, area, where, base):
        x, y, w, h = area
        gap = Inches(0.4)
        cw = (w - gap) // 2
        for k, side in enumerate(("left", "right")):
            cx = x + k * (cw + gap)
            self.box(slide, cx, y, cw, h, A1 if k == 0 else A2, 0.88)
            hd = self.box(slide, cx + Inches(0.3), y + Inches(0.3), cw - Inches(0.6), Inches(0.7), A1 if k == 0 else A2)
            self.shape_text(hd, s.get(f"{side}_heading", ""), 22)
            self.text(slide, cx + Inches(0.3), y + Inches(1.2), cw - Inches(0.6), h - Inches(1.4),
                      s.get(f"{side}_bullets", []), 26, bullets=True, min_size=14, where=where + (" left column" if k == 0 else " right column"))

    def r_question(self, slide, s, area, where, base):
        x, y, w, h = area
        bw, bh = int(w * 0.86), int(h * 0.7)
        bx, by = x + (w - bw) // 2, y + (h - bh) // 2
        self.box(slide, bx, by, bw, bh, A1, 0.88)
        chip = self.box(slide, bx + Inches(0.4), by - Inches(0.3), Inches(1.8), Inches(0.6), A2)
        self.shape_text(chip, t("think", self.lang), 20)
        paras = [s.get("question", "")]
        self.text(slide, bx + Inches(0.5), by + Inches(0.5), bw - Inches(1.0), bh - Inches(1.4), paras, 36, bold=True,
                  anchor=MSO_ANCHOR.MIDDLE, align=PP_ALIGN.CENTER, min_size=22, where=where)
        if s.get("hint"):
            self.text(slide, bx + Inches(0.5), by + bh - Inches(0.9), bw - Inches(1.0), Inches(0.7), [t("hint", self.lang) + s["hint"]], 18,
                      color=MSO_THEME_COLOR.TEXT_2, align=PP_ALIGN.CENTER, where=where + " hint")

    def r_steps(self, slide, s, area, where, base):
        x, y, w, h = area
        steps = s.get("steps", [])
        n = max(1, len(steps))
        if s.get("caption"):
            h -= Inches(0.9)
        arrow = Inches(0.45)
        col = (w - arrow * (n - 1)) / n
        d = min(int(col * 0.6), Inches(1.4))
        cy = y + Inches(0.2)
        for k, st in enumerate(steps):
            cx = int(x + k * (col + arrow))
            c = self.box(slide, cx + int((col - d) / 2), cy, d, d, A1 if k % 2 == 0 else A2, shape=MSO_SHAPE.OVAL)
            self.shape_text(c, str(k + 1), 30 if d > Inches(1) else 22)
            self.text(slide, cx, cy + d + Inches(0.15), int(col), Inches(0.6), [st.get("name", "")], 24, bold=True,
                      align=PP_ALIGN.CENTER, min_size=16, where=f"{where} step name")
            if st.get("desc"):
                self.text(slide, cx, cy + d + Inches(0.8), int(col), h - d - Inches(1.0), [st["desc"]], 18,
                          align=PP_ALIGN.CENTER, color=MSO_THEME_COLOR.TEXT_2, min_size=12, where=f"{where} step description")
            if k < n - 1:
                a = slide.shapes.add_shape(MSO_SHAPE.RIGHT_ARROW, Emu(int(cx + col + arrow * 0.15)), Emu(int(cy + d / 2 - Inches(0.18))),
                                           Emu(int(arrow * 0.7)), Inches(0.36))
                a.fill.solid()
                a.fill.fore_color.theme_color = A3
                a.line.fill.background()
        if s.get("caption"):
            b = self.box(slide, x, y + h + Inches(0.15), w, Inches(0.7), A1, 0.85)
            self.shape_text(b, s["caption"], 20, color=A1)

    def r_quiz(self, slide, s, area, where, base):
        x, y, w, h = area
        qs = s.get("questions", [])
        bh = h / max(1, len(qs))
        for j, q in enumerate(qs):
            qy = int(y + j * bh)
            self.text(slide, x, qy, w, Inches(0.9), [f"{j + 1}. {q.get('q', '')}"], 24, bold=True, min_size=16, where=f"{where} question")
            opts = q.get("options", [])
            cols = 2
            ow = (w - Inches(0.3)) // cols
            oh = min(Inches(0.75), int((bh - Inches(1.1)) / 2 - Inches(0.1)))
            for k, o in enumerate(opts):
                ox = x + (k % cols) * (ow + Inches(0.3))
                oy = qy + Inches(1.0) + (k // cols) * (oh + Inches(0.15))
                b = self.box(slide, ox, oy, ow, oh, A1, 0.85)
                self.shape_text(b, f"{'ABCD'[k]}. {o}", 20, color=TX1, bold=False, align=PP_ALIGN.LEFT)

    def r_summary(self, slide, s, area, where, base):
        x, y, w, h = area
        pts = s.get("points", [])
        cols = 1 if len(pts) <= 3 else 2
        rows = math.ceil(len(pts) / cols)
        gap = Inches(0.25)
        cw = (w - gap * (cols - 1)) / cols
        ch = min(Inches(1.4), (h - gap * (rows - 1)) / rows)
        for k, ptxt in enumerate(pts):
            cx, cy = int(x + (k % cols) * (cw + gap)), int(y + (k // cols) * (ch + gap))
            self.box(slide, cx, cy, int(cw), int(ch), A1, 0.88)
            dot = self.box(slide, cx + Inches(0.25), cy + int(ch / 2 - Inches(0.3)), Inches(0.6), Inches(0.6), A1, shape=MSO_SHAPE.OVAL)
            self.shape_text(dot, str(k + 1), 18)
            self.text(slide, cx + Inches(1.0), cy, int(cw - Inches(1.2)), int(ch), [ptxt], 22, anchor=MSO_ANCHOR.MIDDLE,
                      min_size=14, where=f"{where} point {k + 1}")

    def save(self, path: Path) -> None:
        self.prs.save(str(path))


def render_deck(deck: dict, template: Path | None, out: Path, base_dir: Path, lang: str = "zh") -> tuple[list[str], dict]:
    r = Renderer(template, lang)
    r.render(deck, base_dir)
    r.save(out)
    return r.issues, r.layout_summary()
