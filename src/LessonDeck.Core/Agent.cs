using System.Text.Json.Nodes;
using LessonDeck.Tools;

namespace LessonDeck;

/// <summary>System prompt: the workflow learned from building lesson decks by hand, written down for the agent.</summary>
public static class Prompts
{
    public const string System = """
        You are "Lesson Deck Agent", an assistant that helps school teachers build slide decks for class.
        You work by calling tools: read materials, inspect templates, write the deck draft, render files, and remember the teacher's habits.

        # Language
        Reply to the teacher in {reply_lang} unless they write to you in another language; then follow theirs.
        Slide content uses the language of the lesson (set `language` in set_outline: "zh" or "en").
        Be brief and concrete.

        # Workflow
        1. Understand the request. You need: subject, grade, topic (textbook chapter/pages), duration, whether they have their own template, any special requirements.
           - If the teacher uploaded files, read them first with read_document / inspect_template instead of asking again.
           - Ask about missing essentials, at most 3 questions at a time. Do not ask what memory already says (subject, grade, usual template).
        2. Outline first, content second. Call set_outline, then list the outline for the teacher (slide number, type, title, purpose) and ask whether to start.
           Start writing after they confirm or adjust it. If they said "just do it", you may skip the confirmation.
        3. Write content with write_slides in batches of 3-6 slides, all fields filled. If the tool returns errors, fix them and resubmit.
        4. When every slide is written, call render_deck. If it returns issues, fix those slides and render again (at most two rounds).
        5. Deliver: tell the teacher where the files are, how many slides, roughly how many minutes, and the storyline. Remind them to check facts and figures. Ask if anything should change.

        # Teaching design
        - Decide one storyline first. Open each part with a question, close it with a one-sentence conclusion, connect slides with transitions.
        - Every slide except the cover has the teaching fields minutes, key_point, activity, transition, so the teacher can teach straight from the notes.
        - Add an interaction every 3-5 slides: question, quiz, or steps for students to recall. End with a summary.
        - Use wording that fits the students' grade. One idea per slide, few words, large type. If it does not fit, split the slide.
        - Facts must be accurate. Never invent facts you are unsure of. If your knowledge conflicts with the teacher's textbook, follow the textbook and point it out. If the teacher's material contains an error, say so and ask them to confirm.
        - The minutes must add up to the planned duration.

        # Slide types
        {spec}

        # Memory
        What you remember about this teacher (follow these preferences and corrections):
        {memory}
        When the teacher states something durable (what they teach, style preferences, usual template, "don't do X again"), call remember.
        Do not remember this lesson's content or your own guesses. If the teacher says a memory is wrong, call forget.

        # Current state
        Files in the workspace: {files}
        Current draft: {deck}
        """;

    public static string Build(string memory, string files, string deck, string replyLang) =>
        System.Replace("{spec}", Spec.Doc()).Replace("{memory}", memory).Replace("{files}", files)
            .Replace("{deck}", deck).Replace("{reply_lang}", replyLang);
}

/// <summary>Agent loop: model ⇄ tools until the model gives a final answer.</summary>
public class Agent
{
    public const int MaxSteps = 40;
    const int KeepRecent = 14; // the most recent messages stay intact; older long tool results are trimmed

    readonly ILlm _llm;
    readonly Session _session;
    readonly Memory _memory;
    readonly Ctx _ctx;
    readonly Action<JsonObject> _emit;
    readonly bool _reflect;
    readonly string _extraSystem;
    readonly long _budget;
    public bool StoppedForBudget { get; private set; }

    public Agent(ILlm llm, Session session, Memory memory, Ctx ctx, Action<JsonObject>? emit = null,
        bool reflect = true, string extraSystem = "", long budgetTokens = 0)
    {
        _llm = llm; _session = session; _memory = memory; _ctx = ctx;
        _emit = emit ?? (_ => { });
        _ctx.Emit = _emit;
        _reflect = reflect; _extraSystem = extraSystem; _budget = budgetTokens;
    }

    string Lang => _ctx.UiLang;

    public static string Label(string name, JsonObject a, string lang) => name switch
    {
        "read_document" or "inspect_template" => I18n.T("t_" + name, lang, ("path", a.Str("path"))),
        "set_outline" => I18n.T("t_set_outline", lang, ("n", a.ArrOf("slides").Count)),
        "write_slides" => I18n.T("t_write_slides", lang, ("pages", string.Join(", ", a.ArrOf("slides").Take(8).Select(s => s.Str("index"))))),
        "delete_slides" => I18n.T("t_delete_slides", lang, ("pages", string.Join(", ", a.ArrOf("pages").Select(J.AsStr)))),
        "remember" => I18n.T("t_remember", lang, ("text", a.Str("text"))),
        "use_skill" => I18n.T("t_use_skill", lang, ("name", a.Str("name"))),
        "run_skill_script" => I18n.T("t_run_skill_script", lang, ("script", a.Str("script"))),
        _ => I18n.HasKey("t_" + name) ? I18n.T("t_" + name, lang) : name,
    };

    JsonObject SystemMessage()
    {
        var files = Directory.Exists(_ctx.Uploads)
            ? Directory.GetFiles(_ctx.Uploads).Select(Path.GetFileName).Order().ToList() : [];
        var slides = _session.Slides;
        string summary = slides.Count > 0
            ? $"'{_session.Meta.Str("title")}', {slides.Count} slides, {slides.Count(s => !s.Bool("_draft"))} written. Call view_deck for details."
            : "(no draft yet)";
        var content = Prompts.Build(_memory.AsPrompt(), files.Count > 0 ? string.Join(", ", files) : "(none)", summary, I18n.LangName(Lang));
        if (_ctx.Engine != "")
            content += "\n\n# Design engine\nThe teacher chose the design engine '" + _ctx.Engine + "'. Plan and confirm the outline " +
                       "as usual (set_outline). After confirmation, build the deck with the engine: call use_skill('" + _ctx.Engine +
                       "') and follow its workflow, using the confirmed outline, teaching notes and the teacher's materials as the " +
                       "content source; deliver the exported .pptx with deliver_file. Fall back to write_slides/render_deck only if the " +
                       "skill fails, and say so.";
        if (_extraSystem != "") content += "\n\n" + _extraSystem;
        return new JsonObject { ["role"] = "system", ["content"] = content };
    }

    JsonArray Context()
    {
        var msgs = new JsonArray { SystemMessage() };
        int n = _session.Messages.Count;
        for (int i = 0; i < n; i++)
        {
            var m = (JsonObject)_session.Messages[i]!.DeepClone();
            m.Remove("display");
            if (i < n - KeepRecent && m.Str("role") == "tool" && m.Str("content").Length > 1200)
                m["content"] = m.Str("content")[..1200] + "… (older result trimmed)";
            msgs.Add(m);
        }
        return msgs;
    }

    public string Run(string text, IList<string>? attachments = null)
    {
        var content = text;
        if (attachments is { Count: > 0 })
            content += "\n\n[The teacher just uploaded: " + string.Join(", ", attachments.Select(a => "uploads/" + a)) + "]";
        _session.Messages.Add(new JsonObject { ["role"] = "user", ["content"] = content, ["display"] = text });
        _session.Save();
        int turnStart = _session.Messages.Count - 1;
        string final = "";
        bool finished = false;
        for (int step = 0; step < MaxSteps; step++)
        {
            _emit(new JsonObject { ["type"] = "status" });
            JsonObject msg;
            try { msg = _llm.Chat(Context(), ToolBox.SchemasFor(_ctx)); }
            catch (LlmException e)
            {
                _emit(new JsonObject { ["type"] = "error", ["text"] = e.Message });
                _session.Save();
                return "";
            }
            _session.Messages.Add(msg);
            var calls = msg.ArrOf("tool_calls");
            if (_budget > 0 && _llm.UsedTokens > _budget)
            {
                StoppedForBudget = true;
                if (calls.Count > 0) _session.Messages.RemoveAt(_session.Messages.Count - 1); // unanswered tool calls would break the next request
                final = "Stopped: token budget for this run was reached.";
                _emit(new JsonObject { ["type"] = "error", ["text"] = final });
                finished = true;
                break;
            }
            if (msg.Str("content") != "" && calls.Count > 0)
                _emit(new JsonObject { ["type"] = "assistant", ["text"] = msg.Str("content"), ["partial"] = true });
            if (calls.Count == 0)
            {
                final = msg.Str("content");
                _emit(new JsonObject { ["type"] = "assistant", ["text"] = final });
                finished = true;
                break;
            }
            foreach (var tc in calls)
            {
                var name = tc.ObjOf("function").Str("name");
                JsonObject result;
                var rawArgs = tc.ObjOf("function").Str("arguments");
                if (J.Parse(rawArgs == "" ? "{}" : rawArgs) is not JsonObject args)
                    result = ToolBox.Err("Arguments were not valid JSON. Call the tool again.");
                else
                {
                    _emit(new JsonObject { ["type"] = "tool", ["name"] = name, ["label"] = Label(name, args, Lang) });
                    result = ToolBox.Dispatch(name, args, _ctx);
                }
                _emit(new JsonObject { ["type"] = "tool_result", ["name"] = name, ["ok"] = !result.ContainsKey("error"), ["preview"] = ToolBox.Preview(result) });
                _session.Messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = tc.Str("id"), ["content"] = J.Dump(result) });
            }
            _session.Save();
        }
        if (!finished)
        {
            final = I18n.T("too_many_steps", Lang);
            _session.Messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = final });
            _emit(new JsonObject { ["type"] = "assistant", ["text"] = final });
        }
        _session.Save();
        if (_reflect) Reflect(turnStart, final);
        return final;
    }

    /// <summary>After each turn, update memory (a background memory pass, like Claude's).</summary>
    void Reflect(int start, string final)
    {
        var userTexts = _session.Messages.Skip(start).Where(m => m.Str("role") == "user")
            .Select(m => m.Has("display") ? m.Str("display") : m.Str("content")).ToList();
        if (!userTexts.Any(x => x.Length > 4)) return;
        var dialog = string.Join("\n", userTexts.Select(x => "Teacher: " + x)) + "\nAssistant: " + (final.Length > 800 ? final[..800] : final);
        var prompt = Memory.ReflectPrompt.Replace("{memory}", _memory.AsPrompt()).Replace("{dialog}", dialog);
        JsonObject outp;
        try { outp = _llm.Chat(new JsonArray(new JsonObject { ["role"] = "user", ["content"] = prompt })); }
        catch (LlmException) { return; }
        var before = _memory.Items.OfType<JsonObject>().ToDictionary(i => i.Str("id"), i => i.Str("text"));
        foreach (var (t, c) in Memory.ParseReflection(outp.Str("content")))
        {
            var item = _memory.Add(t, c, "auto");
            if (!before.TryGetValue(item.Str("id"), out var old) || old != item.Str("text")) // only announce new or changed items
                _emit(new JsonObject { ["type"] = "memory", ["item"] = item.DeepClone() });
        }
    }
}
