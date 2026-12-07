"""Sample deck draft for tests: part of a Year 7 (Chinese curriculum) biology lesson on viruses, in Chinese."""
OUTLINE = {
    "title": "病毒", "subject": "生物", "grade": "七年级", "total_minutes": 20,
    "storyline": "病毒长得各不一样（分类）→ 打开看，里面都一样（结构）→ 没有细胞怎么变多（增殖）",
    "slides": [
        {"type": "title", "title": "病毒"}, {"type": "question", "title": "导入"},
        {"type": "two_column", "title": "病毒的分类"}, {"type": "bullets", "title": "病毒的结构"},
        {"type": "steps", "title": "病毒的增殖"}, {"type": "quiz", "title": "小测验"}, {"type": "summary", "title": "课堂小结"},
    ],
}
SLIDES = [
    {"index": 1, "type": "title", "title": "病毒", "subtitle": "七年级生物 · 第五单元"},
    {"index": 2, "type": "question", "title": "导入", "question": "病毒比细菌还小得多，它是活的吗？它有细胞吗？",
     "hint": "回忆一下：细菌有细胞结构", "answer": "病毒是生物，但没有细胞结构", "minutes": 2,
     "key_point": "引出问题：病毒是不是生物、有没有细胞", "activity": "自由回答", "transition": "带着这个问题，先认识病毒有哪些种类。"},
    {"index": 3, "type": "two_column", "title": "病毒的分类", "left_heading": "按寄生的细胞",
     "left_bullets": ["动物病毒：流感病毒、HIV", "植物病毒：烟草花叶病毒", "细菌病毒（噬菌体）"],
     "right_heading": "按形态", "right_bullets": ["杆形：烟草花叶病毒", "球形：流感病毒", "蝌蚪形：噬菌体"], "minutes": 4,
     "key_point": "两种分类依据：寄生的细胞、形态", "activity": "给 6 种病毒分类", "transition": "外形各不一样，里面是不是也不一样？"},
    {"index": 4, "type": "bullets", "title": "病毒的结构", "bullets": ["没有细胞结构", "外部：蛋白质外壳", "内部：遗传物质（DNA 或 RNA）"],
     "emphasis": "病毒 = 蛋白质外壳 + 遗传物质", "minutes": 4, "key_point": "病毒没有细胞结构，只由蛋白质外壳和遗传物质组成",
     "activity": "观察模式图，说出两部分", "transition": "连细胞都没有，它怎么越变越多？"},
    {"index": 5, "type": "steps", "title": "病毒的增殖（以噬菌体为例）",
     "steps": [{"name": "吸附", "desc": "尾丝附着在细菌表面"}, {"name": "注入", "desc": "DNA 注入，外壳留在外面"},
               {"name": "合成", "desc": "利用细菌的物质合成 DNA 和外壳"}, {"name": "组装", "desc": "组装成新的噬菌体"},
               {"name": "释放", "desc": "细菌裂解，子代噬菌体释放"}],
     "caption": "增殖方式：自我复制", "minutes": 5, "key_point": "病毒只提供遗传物质，原料和能量来自宿主细胞",
     "activity": "按顺序说出五个步骤", "transition": "我们来检测一下。"},
    {"index": 6, "type": "quiz", "title": "小测验", "questions": [
        {"q": "噬菌体侵染细菌时，进入细菌体内的是？", "options": ["整个噬菌体", "蛋白质外壳", "DNA", "细菌的 DNA"], "answer": 2, "explain": "只有 DNA 进入"},
        {"q": "合成新病毒的原料来自？", "options": ["病毒自身", "宿主细胞"], "answer": 1, "explain": "原料和能量来自宿主"}],
     "minutes": 3, "key_point": "检测增殖要点", "activity": "举手作答", "transition": "最后我们来总结。"},
    {"index": 7, "type": "summary", "title": "课堂小结", "points": ["分类：按寄生的细胞、按形态", "结构：蛋白质外壳 + 遗传物质，无细胞结构",
                                                           "增殖：在活细胞内自我复制", "病毒离开活细胞不能繁殖"],
     "minutes": 2, "key_point": "回顾三个要点", "activity": "齐读", "transition": "下节课：病毒与人类的关系。"},
]
