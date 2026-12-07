"""分析老师上传的 PPT 模板：版式、占位符、主题配色和字体。"""
from __future__ import annotations

from pathlib import Path

from pptx import Presentation

from .render_pptx import BODY_TYPES, TITLE_TYPES, Renderer, ph_type, read_theme


def inspect_template(path: Path) -> dict:
    prs = Presentation(str(path))
    layouts = []
    for lay in prs.slide_layouts:
        types = [ph_type(p) for p in lay.placeholders]
        layouts.append({"name": lay.name, "has_title": any(t in TITLE_TYPES for t in types),
                        "body_placeholders": sum(t in BODY_TYPES for t in types)})
    r = Renderer(path)
    ratio = prs.slide_width / prs.slide_height
    theme = read_theme(prs)
    usable = any(l["has_title"] for l in layouts)
    return {
        "file": path.name,
        "slide_size": "16:9" if abs(ratio - 16 / 9) < 0.05 else ("4:3" if abs(ratio - 4 / 3) < 0.05 else f"{ratio:.2f}:1"),
        "existing_slides": len(prs.slides),
        "layouts": layouts[:12],
        "will_use": r.layout_summary(),
        "theme": theme,
        "note": ("模板里有标准的标题版式，生成时会沿用模板的标题样式、背景和配色。" if usable else
                 "模板没有标准标题占位符，生成时会沿用背景和主题配色，标题和正文由程序绘制。")
                + " 模板里原有的页面不会保留。",
    }
