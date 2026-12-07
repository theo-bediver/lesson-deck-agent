"""User-facing strings in Chinese and English.

Two different languages matter in this app:
- UI language: what the teacher sees in the app (buttons, errors, activity log).
- Lesson language: the language of the generated deck (slide labels, notes, flow card).
Model-facing text (system prompt, tool descriptions, tool results) is always English;
the model is told which language to reply in.
"""
from __future__ import annotations

LANGS = ("zh", "en")

STR: dict[str, tuple[str, str]] = {
    # errors shown to the teacher
    "err_no_key": ("还没有设置 API Key。请先在“设置”里填写。", "No API key yet. Please add one in Settings."),
    "err_auth": ("API Key 不正确或已失效，请在“设置”里检查。", "The API key is invalid or expired. Please check it in Settings."),
    "err_balance": ("API 账户余额不足，请到服务商网站充值。", "Your API account is out of credit. Please top up on the provider's website."),
    "err_rate": ("请求太频繁或服务繁忙，请稍等一会儿再试。", "Too many requests or the service is busy. Please try again shortly."),
    "err_timeout": ("连接超时，请检查网络后重试。", "The connection timed out. Please check your network and retry."),
    "err_conn": ("连不上模型服务，请检查网络，或确认设置里的接口地址正确。",
                 "Cannot reach the model service. Check your network or the Base URL in Settings."),
    "err_other": ("调用模型出错：", "Model call failed: "),
    "err_program": ("程序出错：", "Unexpected error: "),
    "too_many_steps": ("这次的步骤太多，我先停在这里。你可以说“继续”，我接着做。",
                       "That took too many steps, so I paused here. Say “continue” and I’ll pick up where I left off."),
    "new_session": ("新的备课", "New lesson"),
    # activity log labels
    "t_list_files": ("查看上传的文件", "Checking uploaded files"),
    "t_read_document": ("阅读 {path}", "Reading {path}"),
    "t_inspect_template": ("分析模板 {path}", "Analysing template {path}"),
    "t_set_outline": ("制定大纲（{n} 页）", "Drafting the outline ({n} slides)"),
    "t_write_slides": ("撰写第 {pages} 页", "Writing slide(s) {pages}"),
    "t_delete_slides": ("删除第 {pages} 页", "Deleting slide(s) {pages}"),
    "t_view_deck": ("查看草稿", "Reviewing the draft"),
    "t_render_deck": ("生成 PPT 和讲课流程卡", "Building the PPT and lesson flow card"),
    "t_remember": ("记住：{text}", "Remembering: {text}"),
    "t_forget": ("删除一条记忆", "Forgetting a memory"),
    # memory categories
    "cat_profile": ("身份与教学背景（学科、年级、学校类型）", "Background (subject, grade, school type)"),
    "cat_style": ("课件风格偏好（简洁/丰富、字号、配色、每页字数）", "Slide style (minimal/rich, font size, colours, words per slide)"),
    "cat_template": ("常用模板", "Preferred templates"),
    "cat_teaching": ("教学习惯（环节、提问方式、互动、时长）", "Teaching habits (activities, questioning, timing)"),
    "cat_correction": ("老师纠正过的问题（以后要避免）", "Corrections (things to avoid next time)"),
    # deck / notes / flow card (lesson language)
    "think": ("想一想", "Think"),
    "hint": ("提示：", "Hint: "),
    "minutes": ("【约 {m} 分钟】", "[About {m} min]"),
    "key_point": ("讲清楚：", "Make clear: "),
    "activity": ("学生活动：", "Students: "),
    "answer": ("参考答案：", "Answer: "),
    "quiz_answer": ("第{n}题答案：{a}。", "Q{n} answer: {a}. "),
    "transition": ("过渡语：", "Transition: "),
    "card_title": ("{title}　讲课流程卡", "{title} — Lesson flow card"),
    "card_meta": ("共 {n} 页，约 {m} 分钟", "{n} slides, about {m} min"),
    "card_story": ("一条主线：", "Storyline: "),
    "card_heads": ("页|环节|时间|学生做什么|老师要讲清楚的一句话|过渡语（接下一页）",
                   "#|Section|Time|Students do|The one thing to make clear|Transition to next slide"),
    "card_file": ("讲课流程卡.docx", "Lesson flow card.docx"),
    "deck_default": ("课件", "Lesson"),
}


def norm(lang: str | None) -> str:
    return lang if lang in LANGS else "zh"


def t(key: str, lang: str | None = "zh", **kw) -> str:
    zh, en = STR[key]
    s = en if norm(lang) == "en" else zh
    return s.format(**kw) if kw else s


def lang_name(lang: str | None) -> str:
    return "English" if norm(lang) == "en" else "Simplified Chinese"
