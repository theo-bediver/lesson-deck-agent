"""读取老师上传的资料：txt / md / docx / pdf / pptx。"""
from __future__ import annotations

from pathlib import Path

MAX_CHARS = 8000
TEXT_EXT = {".txt", ".md", ".csv", ".json"}
IMG_EXT = {".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp"}


def read_text_file(p: Path) -> str:
    raw = p.read_bytes()
    for enc in ("utf-8-sig", "gb18030", "big5"):  # 国内 Windows 的记事本文件常是 GBK
        try:
            return raw.decode(enc)
        except UnicodeDecodeError:
            continue
    return raw.decode("utf-8", "ignore")


def extract(p: Path) -> str:
    ext = p.suffix.lower()
    if ext in TEXT_EXT:
        return read_text_file(p)
    if ext == ".docx":
        from docx import Document
        d = Document(str(p))
        parts = [para.text for para in d.paragraphs if para.text.strip()]
        for t in d.tables:
            for r in t.rows:
                parts.append(" | ".join(c.text.strip() for c in r.cells))
        return "\n".join(parts)
    if ext == ".pdf":
        from pypdf import PdfReader
        return "\n".join((pg.extract_text() or "") for pg in PdfReader(str(p)).pages)
    if ext == ".pptx":
        from pptx import Presentation
        out = []
        for i, s in enumerate(Presentation(str(p)).slides, 1):
            texts = [sh.text_frame.text.strip() for sh in s.shapes if sh.has_text_frame and sh.text_frame.text.strip()]
            out.append(f"--- 第{i}页 ---\n" + "\n".join(texts))
        return "\n".join(out)
    if ext in IMG_EXT:
        return "（这是一张图片，可以在 bullets 页的 image 字段里引用。）"
    raise ValueError(f"暂不支持读取 {ext} 文件")


def read_document(path: Path, offset: int = 0) -> dict:
    text = extract(path)
    chunk = text[offset:offset + MAX_CHARS]
    res = {"file": path.name, "total_chars": len(text), "offset": offset, "text": chunk}
    if offset + MAX_CHARS < len(text):
        res["more"] = f"后面还有内容，用 offset={offset + MAX_CHARS} 继续读。"
    return res
