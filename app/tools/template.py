"""Inspect a teacher's PPT template: layouts, placeholders, theme colours and fonts."""
from __future__ import annotations

from pathlib import Path

from pptx import Presentation

from .render_pptx import BODY_TYPES, TITLE_TYPES, Renderer, ph_type, read_theme


def inspect_template(path: Path) -> dict:
    prs = Presentation(str(path))
    layouts = []
    for lay in prs.slide_layouts:
        types = [ph_type(p) for p in lay.placeholders]
        layouts.append({"name": lay.name, "has_title": any(x in TITLE_TYPES for x in types),
                        "body_placeholders": sum(x in BODY_TYPES for x in types)})
    r = Renderer(path)
    ratio = prs.slide_width / prs.slide_height
    usable = any(item["has_title"] for item in layouts)
    return {
        "file": path.name,
        "slide_size": "16:9" if abs(ratio - 16 / 9) < 0.05 else ("4:3" if abs(ratio - 4 / 3) < 0.05 else f"{ratio:.2f}:1"),
        "existing_slides": len(prs.slides),
        "layouts": layouts[:12],
        "will_use": r.layout_summary(),
        "theme": read_theme(prs),
        "note": ("The template has standard title layouts; the deck will reuse its title style, backgrounds and colours."
                 if usable else
                 "The template has no standard title placeholders; the deck will reuse its backgrounds and theme colours, "
                 "and titles/body will be drawn by the program.")
                + " The template's existing slides are not kept.",
    }
