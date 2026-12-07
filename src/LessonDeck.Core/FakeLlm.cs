using System.Text.Json.Nodes;

namespace LessonDeck;

/// <summary>
/// Fake model: no network, follows a fixed script of tool calls (a Year 7 lesson on viruses).
/// Used by tests and by the offline demo (set LESSON_AGENT_FAKE=1).
/// </summary>
public sealed class FakeTeacherLlm : ILlm
{
    public long UsedTokens { get; private set; }

    public static JsonObject Outline => (JsonObject)J.Parse("""
        {"title":"病毒","subject":"生物","grade":"七年级","total_minutes":20,
         "storyline":"病毒长得各不一样（分类）→ 打开看，里面都一样（结构）→ 没有细胞怎么变多（增殖）",
         "slides":[{"type":"title","title":"病毒"},{"type":"question","title":"导入"},{"type":"two_column","title":"病毒的分类"},
                   {"type":"bullets","title":"病毒的结构"},{"type":"steps","title":"病毒的增殖"},{"type":"quiz","title":"小测验"},
                   {"type":"summary","title":"课堂小结"}]}
        """)!;

    public static JsonArray Slides => (JsonArray)J.Parse("""
        [
         {"index":1,"type":"title","title":"病毒","subtitle":"七年级生物 · 第五单元"},
         {"index":2,"type":"question","title":"导入","question":"病毒比细菌还小得多，它是活的吗？它有细胞吗？",
          "hint":"回忆一下：细菌有细胞结构","answer":"病毒是生物，但没有细胞结构","minutes":2,
          "key_point":"引出问题：病毒是不是生物、有没有细胞","activity":"自由回答","transition":"带着这个问题，先认识病毒有哪些种类。"},
         {"index":3,"type":"two_column","title":"病毒的分类","left_heading":"按寄生的细胞",
          "left_bullets":["动物病毒：流感病毒、HIV","植物病毒：烟草花叶病毒","细菌病毒（噬菌体）"],
          "right_heading":"按形态","right_bullets":["杆形：烟草花叶病毒","球形：流感病毒","蝌蚪形：噬菌体"],"minutes":4,
          "key_point":"两种分类依据：寄生的细胞、形态","activity":"给 6 种病毒分类","transition":"外形各不一样，里面是不是也不一样？"},
         {"index":4,"type":"bullets","title":"病毒的结构","bullets":["没有细胞结构","外部：蛋白质外壳","内部：遗传物质（DNA 或 RNA）"],
          "emphasis":"病毒 = 蛋白质外壳 + 遗传物质","minutes":4,"key_point":"病毒没有细胞结构，只由蛋白质外壳和遗传物质组成",
          "activity":"观察模式图，说出两部分","transition":"连细胞都没有，它怎么越变越多？"},
         {"index":5,"type":"steps","title":"病毒的增殖（以噬菌体为例）",
          "steps":[{"name":"吸附","desc":"尾丝附着在细菌表面"},{"name":"注入","desc":"DNA 注入，外壳留在外面"},
                   {"name":"合成","desc":"利用细菌的物质合成 DNA 和外壳"},{"name":"组装","desc":"组装成新的噬菌体"},
                   {"name":"释放","desc":"细菌裂解，子代噬菌体释放"}],
          "caption":"增殖方式：自我复制","minutes":5,"key_point":"病毒只提供遗传物质，原料和能量来自宿主细胞",
          "activity":"按顺序说出五个步骤","transition":"我们来检测一下。"},
         {"index":6,"type":"quiz","title":"小测验","questions":[
           {"q":"噬菌体侵染细菌时，进入细菌体内的是？","options":["整个噬菌体","蛋白质外壳","DNA","细菌的 DNA"],"answer":2,"explain":"只有 DNA 进入"},
           {"q":"合成新病毒的原料来自？","options":["病毒自身","宿主细胞"],"answer":1,"explain":"原料和能量来自宿主"}],
          "minutes":3,"key_point":"检测增殖要点","activity":"举手作答","transition":"最后我们来总结。"},
         {"index":7,"type":"summary","title":"课堂小结","points":["分类：按寄生的细胞、按形态","结构：蛋白质外壳 + 遗传物质，无细胞结构",
           "增殖：在活细胞内自我复制","病毒离开活细胞不能繁殖"],
          "minutes":2,"key_point":"回顾三个要点","activity":"齐读","transition":"下节课：病毒与人类的关系。"}
        ]
        """)!;

    static readonly string[] GoWords = ["开始", "可以", "确认", "做吧", "start", "go ahead", "build"];

    public JsonObject Chat(JsonArray messages, JsonArray? tools = null)
    {
        UsedTokens += 1000;
        var last = messages[^1]!;
        if (last.Str("role") == "user" && last.Str("content").StartsWith("You maintain a teacher"))
            return ScriptedLlm.Say("""{"items":[{"text":"教七年级生物，喜欢简洁的课件","category":"profile"}]}""");
        if (tools == null) return ScriptedLlm.Say("OK");
        // what the teacher said this turn, and the tools already called this turn
        int i = messages.Select((m, k) => (m, k)).Where(x => x.m.Str("role") == "user").Max(x => x.k);
        var said = messages[i].Str("content");
        var names = messages.Skip(i + 1).Where(m => m.Str("role") == "assistant")
            .SelectMany(m => m.ArrOf("tool_calls")).Select(c => c.ObjOf("function").Str("name")).ToList();
        var results = messages.Skip(i + 1).Where(m => m.Str("role") == "tool").ToList();
        var toolNames = tools.Select(t => t.ObjOf("function").Str("name")).ToHashSet();
        bool unattendedGenerate = messages[0].Str("content").Contains("GENERATE PHASE");
        if (unattendedGenerate || GoWords.Any(w => said.Contains(w, StringComparison.OrdinalIgnoreCase)))
        {
            var slides = Slides;
            if (!names.Contains("write_slides")) return ScriptedLlm.ToolCall("write_slides", new JsonObject { ["slides"] = J.Arr(slides.Take(4).Select(s => s.Clone())) });
            if (names.Count(n => n == "write_slides") == 1) return ScriptedLlm.ToolCall("write_slides", new JsonObject { ["slides"] = J.Arr(slides.Skip(4).Select(s => s.Clone())) }, 1);
            if (!names.Contains("render_deck")) return ScriptedLlm.ToolCall("render_deck", new JsonObject());
            var res = J.Parse(results[^1].Str("content"));
            var files = res.ArrOf("files").Select(J.AsStr).ToList();
            return ScriptedLlm.Say($"做好了！共 {slides.Count} 页，约 20 分钟。\n- PPT：{files.ElementAtOrDefault(0)}\n- 讲课流程卡：{files.ElementAtOrDefault(1)}\n请打开检查，尤其是知识点。需要调整哪里告诉我。");
        }
        if (!names.Contains("set_outline") && toolNames.Contains("set_outline")) return ScriptedLlm.ToolCall("set_outline", Outline);
        var lines = string.Join("\n", Outline.ArrOf("slides").Select((s, k) => $"{k + 1}. {s.Str("title")}"));
        return ScriptedLlm.Say($"我先拟了大纲（主线：{Outline.Str("storyline")}）：\n{lines}\n可以开始做了吗？");
    }
}
