using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LessonDeck.Lessons;
using LessonDeck.Render;
using LessonDeck.Skills;

namespace LessonDeck.Tools;

/// <summary>Tools the agent can call. Each tool = a JSON Schema (for the model) + a function (does the work).</summary>
public static class ToolBox
{
    record ToolDef(JsonObject Schema, Func<Ctx, JsonObject, JsonObject> Fn);

    static readonly Dictionary<string, ToolDef> Registry = new();

    static void Tool(string name, string description, JsonObject properties, string[] required, Func<Ctx, JsonObject, JsonObject> fn)
    {
        Registry[name] = new ToolDef(new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject
            {
                ["name"] = name, ["description"] = description,
                ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = J.Strs(required) },
            },
        }, fn);
    }

    static JsonObject P(string type, string? desc = null, JsonObject? extra = null)
    {
        var o = new JsonObject { ["type"] = type };
        if (desc != null) o["description"] = desc;
        if (extra != null) foreach (var (k, v) in extra) o[k] = v?.DeepClone();
        return o;
    }

    static JsonObject Props(params (string k, JsonObject v)[] kv)
    {
        var o = new JsonObject();
        foreach (var (k, v) in kv) o[k] = v;
        return o;
    }

    // Tools allowed in each unattended phase (chat mode allows everything except the unattended-only tools)
    static readonly Dictionary<string, HashSet<string>> PhaseTools = new()
    {
        ["outline"] = ["list_files", "read_document", "inspect_template", "set_outline", "view_deck", "request_info", "remember"],
        ["plan"] = ["list_files", "read_document", "create_inbox_item", "list_inbox"],
    };
    static readonly HashSet<string> UnattendedOnly = ["request_info", "create_inbox_item", "list_inbox"];
    public static readonly HashSet<string> SkillTools = ["use_skill", "read_file", "list_dir", "write_file", "run_skill_script", "deliver_file"];

    public static bool Allowed(string name, Ctx ctx)
    {
        if (SkillTools.Contains(name) && !(ctx.Engine != "" || ctx.ActiveSkill != "" || ctx.Mode == "chat")) return false;
        if (PhaseTools.TryGetValue(ctx.Mode, out var set)) return set.Contains(name);
        if (ctx.Mode == "chat") return !UnattendedOnly.Contains(name);
        return name is not ("create_inbox_item" or "list_inbox"); // generate phase
    }

    public static JsonArray SchemasFor(Ctx ctx)
    {
        var all = J.Arr(Registry.Where(kv => Allowed(kv.Key, ctx)).Select(kv => (JsonNode?)kv.Value.Schema.DeepClone()));
        // MCP tools from configured servers: only in chat, where the teacher sees each call (never in unattended runs)
        if (ctx.Mode == "chat" && ctx.Mcp != null)
            foreach (var schema in ctx.Mcp.Schemas()) all.Add(schema);
        return all;
    }

    public static IEnumerable<string> Names => Registry.Keys;

    public static JsonObject Dispatch(string name, JsonObject args, Ctx ctx)
    {
        if (name.StartsWith(global::LessonDeck.Mcp.McpHub.Prefix) && !Registry.ContainsKey(name))
        {
            if (ctx.Mode != "chat" || ctx.Mcp == null) return Err($"{name} is not available in this phase ({ctx.Mode}).");
            return ctx.Mcp.Call(name, args);
        }
        if (!Registry.TryGetValue(name, out var t)) return Err($"There is no tool named {name}.");
        if (!Allowed(name, ctx)) return Err($"{name} is not available in this phase ({ctx.Mode}).");
        try { return t.Fn(ctx, args); }
        catch (ToolError e) { return Err(e.Message); }
        catch (Exception e) { return Err($"{e.GetType().Name}: {e.Message}"); } // tool errors go back to the model so it can fix them
    }

    public static JsonObject Err(string msg) => new() { ["error"] = msg };

    public static string Preview(JsonObject result)
    {
        var s = J.Dump(result);
        return s.Length < 200 ? s : s[..200] + "…";
    }

    public static string SafeName(string name)
    {
        var s = Regex.Replace(name, @"[^\w一-鿿\- ]+", "").Trim();
        if (s.Length > 40) s = s[..40].Trim();
        return s == "" ? "lesson" : s;
    }

    static string DoneRoot(Ctx ctx) => ctx.DoneDir ?? Path.Combine(ctx.Workspace, "output");

    static ToolBox()
    {
        // ---------------- files ----------------
        Tool("list_files", "List files the teacher uploaded (course requirements, textbook pages, templates, images).", new JsonObject(), [],
            (ctx, a) =>
            {
                var rows = new JsonArray();
                if (Directory.Exists(ctx.Uploads))
                    foreach (var p in Directory.GetFiles(ctx.Uploads).OrderBy(x => x, StringComparer.Ordinal))
                    {
                        var ext = Path.GetExtension(p).ToLowerInvariant();
                        var kind = ext == ".pptx" ? "template/deck" : Documents.ImageExt.Contains(ext) ? "image" : "document";
                        rows.Add(new JsonObject { ["path"] = "uploads/" + Path.GetFileName(p), ["kind"] = kind, ["kb"] = (new FileInfo(p).Length + 512) / 1024 });
                    }
                var res = new JsonObject { ["files"] = rows };
                if (rows.Count == 0) res["note"] = "No files uploaded yet.";
                return res;
            });

        Tool("read_document", "Read an uploaded document (txt/md/docx/pdf/pptx). Long documents are read in chunks.",
            Props(("path", P("string", "e.g. uploads/requirements.docx")), ("offset", P("integer", "character offset to start from, default 0"))),
            ["path"], (ctx, a) => Documents.Read(ctx.Resolve(a.Str("path")), (int)(a.Dbl("offset") ?? 0)));

        Tool("inspect_template", "Inspect the teacher's PPT template: aspect ratio, layouts, theme colours/fonts, and which layouts will be used.",
            Props(("path", P("string", "e.g. uploads/my-template.pptx"))), ["path"],
            (ctx, a) =>
            {
                var p = ctx.Resolve(a.Str("path"));
                if (!p.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase))
                    return Err("The template must be a .pptx file (ask the teacher to re-save an old .ppt as .pptx).");
                return TemplateInspector.Inspect(p);
            });

        // ---------------- deck draft ----------------
        Tool("set_outline",
            "Set the deck outline. Replaces any previous draft. slides only need type and title (plus the goal of each slide); " +
            "write the full content afterwards with write_slides in batches.",
            Props(("title", P("string", "lesson topic")), ("subject", P("string")), ("grade", P("string")),
                ("language", P("string", "language of the slides and notes", new JsonObject { ["enum"] = J.Strs(["zh", "en"]) })),
                ("total_minutes", P("number", "total time for this lesson / segment (minutes)")),
                ("storyline", P("string", "one-sentence storyline that ties the parts together (≤80 units)")),
                ("template", P("string", "template path; leave empty for the built-in theme")),
                ("slides", P("array", null, new JsonObject
                {
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject
                        {
                            ["type"] = new JsonObject { ["type"] = "string", ["enum"] = J.Strs(Spec.Types.Keys) },
                            ["title"] = new JsonObject { ["type"] = "string" }, ["goal"] = new JsonObject { ["type"] = "string" },
                        },
                        ["required"] = J.Strs(["type", "title"]),
                    },
                }))),
            ["title", "slides"], SetOutline);

        Tool("write_slides",
            "Write or replace the full content of some slides. Each item needs `index` (1-based slide number) and all fields " +
            "for its type (see 'Slide types' in the system prompt). Set insert_after=true to insert a new slide after `index`.",
            Props(("slides", P("array", "slide objects, each with index and type", new JsonObject { ["items"] = new JsonObject { ["type"] = "object" } }))),
            ["slides"], WriteSlides);

        Tool("delete_slides", "Delete slides.",
            Props(("pages", P("array", "1-based slide numbers", new JsonObject { ["items"] = new JsonObject { ["type"] = "integer" } }))), ["pages"],
            (ctx, a) =>
            {
                var drop = a.ArrOf("pages").Select(J.AsDbl).Where(x => x.HasValue).Select(x => (int)x!.Value).ToHashSet();
                var slides = ctx.Session.Slides;
                var keep = slides.Select((s, i) => (s, i)).Where(x => !drop.Contains(x.i + 1)).Select(x => x.s?.DeepClone()).ToList();
                ctx.Session.Deck["slides"] = J.Arr(keep);
                ctx.Session.Save();
                ctx.Emit(new JsonObject { ["type"] = "deck", ["deck"] = ctx.Session.Deck.DeepClone() });
                return new JsonObject { ["ok"] = true, ["total_pages"] = keep.Count };
            });

        Tool("view_deck", "View the current draft: each slide's type, title, whether it is written, and its minutes.", new JsonObject(), [],
            (ctx, a) =>
            {
                var rows = new JsonArray();
                int i = 0;
                foreach (var s in ctx.Session.Slides)
                    rows.Add(new JsonObject
                    {
                        ["page"] = ++i, ["type"] = s.Str("type"), ["title"] = s.Str("title"), ["done"] = !s.Bool("_draft"),
                        ["minutes"] = s?["minutes"]?.DeepClone(),
                    });
                return new JsonObject { ["meta"] = ctx.Session.Meta.DeepClone(), ["slides"] = rows };
            });

        Tool("render_deck", "Build the PPT (with speaker notes) and the one-page lesson flow card, and check the layout. Call after every slide is written.",
            new JsonObject(), [], RenderDeckTool);

        // ---------------- memory ----------------
        Tool("remember",
            "Remember a durable fact the teacher stated that will matter for future lessons (subject/grade, style preferences, " +
            "preferred template, teaching habits, corrections). Not this lesson's content. Write it in the teacher's language.",
            Props(("text", P("string", "one sentence, e.g. 'Teaches Year 7 biology; likes minimal slides, ≤4 bullets'")),
                ("category", P("string", null, new JsonObject { ["enum"] = J.Strs(Memory.Categories) }))),
            ["text", "category"],
            (ctx, a) =>
            {
                var item = ctx.Memory.Add(a.Str("text"), a.Str("category"), "agent");
                ctx.Emit(new JsonObject { ["type"] = "memory", ["item"] = item.DeepClone() });
                return new JsonObject { ["ok"] = true, ["id"] = item.Str("id") };
            });

        Tool("forget", "Delete a memory item (when the teacher says it is wrong or no longer applies).",
            Props(("id", P("string"))), ["id"], (ctx, a) => new JsonObject { ["ok"] = ctx.Memory.Remove(a.Str("id")) });

        // ---------------- skills (design engines such as PPT Master) ----------------
        Tool("list_skills", "List installed skills (workflows such as PPT Master) and whether they are ready to use.", new JsonObject(), [],
            (ctx, a) => new JsonObject
            {
                ["skills"] = J.Arr(SkillManager.ListInstalled().Select(x => (JsonNode?)new JsonObject
                {
                    ["name"] = x.Str("name"), ["ready"] = x.Bool("ready"), ["description"] = x.Str("description"),
                })),
                ["engine"] = ctx.Engine == "" ? "built-in" : ctx.Engine,
            });

        Tool("use_skill", "Load a skill's instructions (SKILL.md) and make it the active skill. Follow them step by step afterwards.",
            Props(("name", P("string"))), ["name"], UseSkill);

        Tool("read_file", "Read a text file from the active skill or the lesson folder (chunked).",
            Props(("path", P("string")), ("offset", P("integer"))), ["path"],
            (ctx, a) =>
            {
                var p = ctx.Readable(a.Str("path"));
                if (Directory.Exists(p)) return Err("That is a folder; use list_dir.");
                var text = Documents.ReadText(p);
                int off = Math.Clamp((int)(a.Dbl("offset") ?? 0), 0, text.Length);
                var chunk = text.Substring(off, Math.Min(12000, text.Length - off));
                var res = new JsonObject { ["path"] = p.Replace('\\', '/'), ["total_chars"] = text.Length, ["text"] = chunk };
                if (off + 12000 < text.Length) res["more"] = $"call again with offset={off + 12000}";
                return res;
            });

        Tool("list_dir", "List a folder in the active skill or the lesson folder.", Props(("path", P("string"))), ["path"],
            (ctx, a) =>
            {
                var p = ctx.Readable(a.Str("path"));
                var rows = new JsonArray();
                foreach (var c in Directory.EnumerateFileSystemEntries(p).OrderBy(x => x, StringComparer.Ordinal).Take(300))
                {
                    var isDir = Directory.Exists(c);
                    rows.Add(new JsonObject
                    {
                        ["name"] = Path.GetFileName(c) + (isDir ? "/" : ""),
                        ["kb"] = isDir ? null : (new FileInfo(c).Length + 512) / 1024,
                    });
                }
                return new JsonObject { ["path"] = p.Replace('\\', '/'), ["entries"] = rows };
            });

        Tool("write_file", "Write a text file under the projects folder of the lesson folder (e.g. SVG pages, specs).",
            Props(("path", P("string", "absolute, or relative to the projects folder")), ("content", P("string"))), ["path", "content"],
            (ctx, a) =>
            {
                var root = Path.GetFullPath(ctx.Projects);
                var path = a.Str("path");
                var p = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
                if (!Ctx.Under(p, root)) return Err($"Files can only be written under {root.Replace('\\', '/')}");
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                var content = a.Str("content");
                File.WriteAllText(p, content, new System.Text.UTF8Encoding(false));
                return new JsonObject { ["ok"] = true, ["path"] = p.Replace('\\', '/'), ["chars"] = content.Length };
            });

        Tool("run_skill_script", "Run one of the active skill's Python scripts (in its own environment, working directory = projects folder).",
            Props(("script", P("string", "e.g. scripts/project_manager.py")),
                ("args", P("array", null, new JsonObject { ["items"] = new JsonObject { ["type"] = "string" } })),
                ("timeout", P("integer", "seconds, default 300, max 900"))), ["script"],
            (ctx, a) =>
            {
                if (ctx.ActiveSkill == "") return Err("Call use_skill first.");
                var d = SkillManager.SkillDir(ctx.ActiveSkill).Replace('\\', '/');
                var script = a.Str("script").Replace('\\', '/').Replace("${SKILL_DIR}/", "").Replace(d + "/", "");
                var pre = "skills/" + ctx.ActiveSkill + "/";
                if (script.StartsWith(pre)) script = script[pre.Length..];
                var args = a.ArrOf("args").Select(J.AsStr).ToList();
                return SkillManager.RunScript(ctx.ActiveSkill, script, args, ctx.Projects, (int)(a.Dbl("timeout") ?? 300));
            });

        Tool("deliver_file", "Hand a finished .pptx (made with a skill) to the teacher: copies it to the finished-lessons folder and writes the flow card.",
            Props(("path", P("string")), ("title", P("string", "lesson title for the folder name"))), ["path"], DeliverFile);

        // ---------------- unattended runs ----------------
        Tool("request_info",
            "Unattended runs only: the teacher is not present and essential information is missing (and not in memory). " +
            "Record the questions for the teacher instead of guessing, then finish.",
            Props(("questions", P("array", "1-3 short questions in the teacher's language", new JsonObject { ["items"] = new JsonObject { ["type"] = "string" } }))),
            ["questions"],
            (ctx, a) =>
            {
                var qs = a.ArrOf("questions").Select(q => J.AsStr(q).Trim()).Where(q => q != "").Take(3).ToList();
                if (qs.Count == 0) return Err("questions must not be empty");
                ctx.OnInfoNeeded?.Invoke(qs);
                return new JsonObject { ["ok"] = true, ["next"] = "Stop here and reply with one short sentence." };
            });

        Tool("list_inbox", "Weekly planning only: list lessons already waiting in the inbox, to avoid duplicates.", new JsonObject(), [],
            (ctx, a) =>
            {
                var lay = Layout.Ensure(ctx.Workspace, ctx.UiLang);
                return new JsonObject
                {
                    ["inbox"] = J.Strs(Directory.EnumerateFileSystemEntries(lay.Inbox).Select(Path.GetFileName).Where(n => !n!.StartsWith('.')).Order()!),
                    ["done"] = J.Strs(Directory.GetDirectories(lay.Done).Select(Path.GetFileName).Order().TakeLast(30)!),
                };
            });

        Tool("create_inbox_item",
            "Weekly planning only: create one lesson to prepare in the inbox, with a task description the outline phase will read.",
            Props(("name", P("string", "folder name, e.g. '2026-12-15 Viruses' or '2026-12-15 病毒'")),
                ("task", P("string", "plain-language task: subject, grade, topic, textbook pages, duration, language, special requests"))),
            ["name", "task"],
            (ctx, a) => ctx.OnNewItem == null ? Err("Not available here.")
                : new JsonObject { ["ok"] = true, ["created"] = ctx.OnNewItem(a.Str("name"), a.Str("task")) });
    }

    static JsonObject SetOutline(Ctx ctx, JsonObject a)
    {
        var slides = a.ArrOf("slides");
        if (slides.Count == 0) return Err("slides must not be empty");
        var bad = slides.Select((s, i) => (s, i)).Where(x => !Spec.Types.ContainsKey(x.s.Str("type")))
            .Select(x => $"slide {x.i + 1}: type '{x.s.Str("type")}' is not supported").ToList();
        if (bad.Count > 0) return Err(string.Join("; ", bad));
        var template = a.Str("template");
        if (template != "") ctx.Resolve(template);
        var lang = a.Str("language");
        ctx.Session.Deck = new JsonObject
        {
            ["meta"] = new JsonObject
            {
                ["title"] = a.Str("title"), ["subject"] = a.Str("subject"), ["grade"] = a.Str("grade"),
                ["language"] = I18n.Norm(lang == "" ? ctx.UiLang : lang), ["total_minutes"] = a.Dbl("total_minutes") ?? 0,
                ["storyline"] = a.Str("storyline"), ["template"] = template,
            },
            ["slides"] = J.Arr(slides.Select(s => (JsonNode?)new JsonObject
            {
                ["type"] = s.Str("type"), ["title"] = s.Str("title"), ["goal"] = s.Str("goal"), ["_draft"] = true,
            })),
        };
        ctx.Session.Title = a.Str("title");
        ctx.Session.Save();
        ctx.Emit(new JsonObject { ["type"] = "deck", ["deck"] = ctx.Session.Deck.DeepClone() });
        return new JsonObject
        {
            ["ok"] = true, ["pages"] = slides.Count,
            ["next"] = "Show the outline to the teacher. After confirmation, write full slides with write_slides (3-6 per call), then call render_deck.",
        };
    }

    static JsonObject WriteSlides(Ctx ctx, JsonObject a)
    {
        var deck = ctx.Session.Slides;
        if (deck.Count == 0) return Err("No outline yet. Call set_outline first.");
        var errors = new List<string>();
        var done = new List<int>();
        var items = a.ArrOf("slides").OfType<JsonObject>().Select(x => (JsonObject)x.DeepClone())
            .OrderBy(x => J.AsDbl(x["index"]) ?? 0).ToList();
        if (items.Count == 0) errors.Add("slides must be a non-empty list of slide objects.");
        foreach (var s in items)
        {
            var ix = J.AsDbl(s["index"]);
            if (ix is null) { errors.Add("Every slide needs an `index` (1-based slide number)."); continue; }
            int idx = (int)ix.Value - 1;
            bool insert = s.Bool("insert_after");
            s.Remove("index");
            s.Remove("insert_after");
            var errs = Spec.Validate(idx, s);
            if (errs.Count > 0) { errors.AddRange(errs); continue; }
            if (insert && idx >= 0 && idx < deck.Count) { deck.Insert(idx + 1, s); done.Add(idx + 2); }
            else if (idx >= 0 && idx < deck.Count) { deck[idx] = s; done.Add(idx + 1); }
            else if (idx == deck.Count) { deck.Add(s); done.Add(idx + 1); }
            else errors.Add($"Slide {idx + 1} is out of range (the deck has {deck.Count} slides).");
        }
        ctx.Session.Save();
        ctx.Emit(new JsonObject { ["type"] = "deck", ["deck"] = ctx.Session.Deck.DeepClone() });
        var drafts = deck.Select((s, i) => (s, i)).Where(x => x.s.Bool("_draft")).Select(x => x.i + 1);
        var res = new JsonObject
        {
            ["written"] = J.Arr(done.Select(d => (JsonNode?)d)), ["total_pages"] = deck.Count,
            ["still_empty"] = J.Arr(drafts.Select(d => (JsonNode?)d)),
        };
        if (errors.Count > 0)
        {
            res["errors"] = J.Strs(errors);
            res["fix"] = "Fix these slides as described and call write_slides again.";
        }
        return res;
    }

    static JsonObject RenderDeckTool(Ctx ctx, JsonObject a)
    {
        var slides = ctx.Session.Slides;
        if (slides.Count == 0) return Err("The draft is empty.");
        var drafts = slides.Select((s, i) => (s, i)).Where(x => x.s.Bool("_draft")).Select(x => x.i + 1).ToList();
        if (drafts.Count > 0) return Err($"These slides have no content yet: [{string.Join(", ", drafts)}]. Call write_slides first.");
        var meta = ctx.Session.Meta;
        var lang = I18n.Norm(meta.Has("language") ? meta.Str("language") : ctx.UiLang);
        var tpl = meta.Has("template") ? ctx.Resolve(meta.Str("template")) : null;
        var name = SafeName(meta.Has("title") ? meta.Str("title") : I18n.T("deck_default", lang));
        var folder = Path.Combine(DoneRoot(ctx), name);
        Directory.CreateDirectory(folder);
        string pptx = Path.Combine(folder, name + ".pptx"), card = Path.Combine(folder, I18n.T("card_file", lang));
        var (issues, layouts) = DeckRenderer.Render(ctx.Session.Deck, tpl, pptx, ctx.Workspace, lang);
        FlowCard.Render(ctx.Session.Deck, card, lang);
        var miss = Spec.MissingTeaching(slides);
        if (miss.Count > 0) issues.Add($"These slides lack key_point or transition: [{string.Join(", ", miss)}]");
        double total = slides.Sum(s => s.Dbl("minutes") ?? 0), want = meta.Dbl("total_minutes") ?? 0;
        if (want > 0 && Math.Abs(total - want) > Math.Max(3, want * 0.15))
            issues.Add($"Slide minutes add up to {J.Num(total)}, but the plan is {J.Num(want)} minutes. Adjust `minutes`.");
        var rel = new List<string> { ctx.Rel(pptx), ctx.Rel(card) };
        ctx.Session.Outputs = rel;
        ctx.Session.Save();
        ctx.OnRendered?.Invoke(rel, issues);
        ctx.Emit(new JsonObject { ["type"] = "files", ["files"] = J.Strs(rel) });
        return new JsonObject
        {
            ["files"] = J.Strs(rel), ["layouts_used"] = layouts, ["issues"] = J.Strs(issues),
            ["next"] = "If there are issues, fix those slides and render again; otherwise tell the teacher the files are ready and ask them to check.",
        };
    }

    static JsonObject UseSkill(Ctx ctx, JsonObject a)
    {
        var name = a.Str("name");
        var st = SkillManager.Status(name);
        if (!st.Bool("installed")) return Err($"Skill {name} is not installed.");
        if (!st.Bool("ready"))
            return Err($"Skill {name} is installed but its Python environment is not ready. Ask the teacher to finish setup in Settings.");
        var d = SkillManager.SkillDir(name);
        ctx.ActiveSkill = name;
        Directory.CreateDirectory(ctx.Projects);
        var dp = d.Replace('\\', '/');
        var text = Documents.ReadText(Path.Combine(d, "SKILL.md")).Replace("${SKILL_DIR}", dp);
        return new JsonObject
        {
            ["skill_dir"] = dp, ["projects_dir"] = ctx.Projects.Replace('\\', '/'),
            ["how_to"] = "Read referenced files with read_file using absolute paths under skill_dir. " +
                         "Instead of shell commands, run the skill's Python scripts with run_skill_script(script='scripts/<name>.py', args=[...]); " +
                         "they run with the working directory projects_dir. Write files only under projects_dir with write_file. " +
                         "When a .pptx is exported, call deliver_file with its path. " +
                         "Blocking confirmation gates: in chat, ask the teacher; in an unattended generate phase, the confirmed outline counts as approval.",
            ["skill_md"] = text.Length > 30000 ? text[..30000] : text,
        };
    }

    static JsonObject DeliverFile(Ctx ctx, JsonObject a)
    {
        var src = ctx.Readable(a.Str("path"));
        if (!src.EndsWith(".pptx", StringComparison.OrdinalIgnoreCase)) return Err("Only .pptx files can be delivered.");
        var meta = ctx.Session.Meta;
        var lang = I18n.Norm(meta.Has("language") ? meta.Str("language") : ctx.UiLang);
        var title = a.Str("title");
        var name = SafeName(title != "" ? title : meta.Has("title") ? meta.Str("title") : Path.GetFileNameWithoutExtension(src));
        var folder = Path.Combine(DoneRoot(ctx), name);
        Directory.CreateDirectory(folder);
        var dest = Path.Combine(folder, name + ".pptx");
        File.Copy(src, dest, true);
        var files = new List<string> { dest };
        if (ctx.Session.Slides.Count > 0)
        {
            var card = Path.Combine(folder, I18n.T("card_file", lang));
            FlowCard.Render(ctx.Session.Deck, card, lang);
            files.Add(card);
        }
        var rel = files.Select(ctx.Rel).ToList();
        ctx.Session.Outputs = rel;
        ctx.Session.Save();
        ctx.OnRendered?.Invoke(rel, []);
        ctx.Emit(new JsonObject { ["type"] = "files", ["files"] = J.Strs(rel) });
        return new JsonObject { ["files"] = J.Strs(rel) };
    }
}
