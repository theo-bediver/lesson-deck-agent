using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LessonDeck.Lessons;

namespace LessonDeck.Skills;

/// <summary>
/// Skills: SKILL.md-style workflows (e.g. PPT Master) that the agent can load and follow.
/// A skill lives in &lt;data&gt;/skills/&lt;name&gt;/ with a SKILL.md (front matter: name, description).
/// Skills with Python scripts get their own virtual environment in &lt;data&gt;/envs/&lt;name&gt;/, created with a Python 3.10+
/// found on the computer, so the app never bundles their (large) dependencies.
/// The agent gets narrow tools: read files in the skill and the lesson folder, write only under projects/,
/// and run only scripts that belong to the active skill.
/// </summary>
public static class SkillManager
{
    public const string PipIndex = "https://pypi.tuna.tsinghua.edu.cn/simple"; // fast from mainland China

    public record KnownSkill(string Label, string Repo, string Subdir, string[] Urls, string License);

    public static readonly Dictionary<string, KnownSkill> Known = new()
    {
        ["ppt-master"] = new("PPT Master", "https://github.com/hugohe3/ppt-master", "skills/ppt-master",
            ["https://codeload.github.com/hugohe3/ppt-master/zip/refs/heads/main"], "MIT, Copyright (c) 2025-2026 Hugo He"),
    };

    static readonly ConcurrentDictionary<string, JsonObject> Jobs = new(); // install progress per skill

    static string Root(string sub)
    {
        var p = Path.Combine(Settings.DataDir(), sub);
        Directory.CreateDirectory(p);
        return p;
    }

    public static string SkillDir(string name) => Path.Combine(Root("skills"), name);
    static string EnvDir(string name) => Path.Combine(Root("envs"), name);
    public static string VenvPython(string name) =>
        Path.Combine(EnvDir(name), OperatingSystem.IsWindows() ? Path.Combine("Scripts", "python.exe") : Path.Combine("bin", "python"));

    static Dictionary<string, string> FrontMatter(string text)
    {
        var res = new Dictionary<string, string>();
        var m = Regex.Match(text, @"^---\s*\n(.*?)\n---", RegexOptions.Singleline);
        if (!m.Success) return res;
        foreach (var key in new[] { "name", "description" })
        {
            var mm = Regex.Match(m.Groups[1].Value, $@"^{key}:\s*(?:>-?|\|)?\s*(.*?)(?=^\w[\w-]*:|\z)", RegexOptions.Singleline | RegexOptions.Multiline);
            if (mm.Success) res[key] = Regex.Replace(mm.Groups[1].Value, @"\s+", " ").Trim();
        }
        return res;
    }

    public static JsonObject Status(string name)
    {
        var d = SkillDir(name);
        var st = new JsonObject
        {
            ["name"] = name, ["installed"] = File.Exists(Path.Combine(d, "SKILL.md")), ["env"] = File.Exists(VenvPython(name)),
            ["needs_env"] = File.Exists(Path.Combine(d, "requirements.txt")),
            ["job"] = Jobs.TryGetValue(name, out var j) ? j.DeepClone() : null,
        };
        var meta = Path.Combine(d, ".lda.json");
        if (File.Exists(meta) && J.Parse(File.ReadAllText(meta)) is JsonObject mo)
            foreach (var (k, v) in mo) st[k] = v?.DeepClone();
        st["ready"] = st.Bool("installed") && (!st.Bool("needs_env") || st.Bool("env_ok"));
        return st;
    }

    public static List<JsonObject> ListInstalled()
    {
        var rows = new List<JsonObject>();
        foreach (var d in Directory.GetDirectories(Root("skills")).Order(StringComparer.Ordinal))
        {
            var md = Path.Combine(d, "SKILL.md");
            if (!File.Exists(md)) continue;
            var fm = FrontMatter(Render.Documents.ReadText(md));
            var st = Status(Path.GetFileName(d));
            var desc = fm.GetValueOrDefault("description", "");
            st["description"] = desc.Length > 300 ? desc[..300] : desc;
            rows.Add(st);
        }
        return rows;
    }

    // ---------------- installing ----------------
    static (int code, string output) RunProcess(string exe, IEnumerable<string> args, string? cwd = null, int timeoutMs = 20000, Action<string>? onLine = null,
        Dictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = cwd ?? "",
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (env != null) foreach (var (k, v) in env) psi.Environment[k] = v;
        using var p = new Process { StartInfo = psi };
        var outp = new StringBuilder();
        var gate = new object();
        void Got(string? l)
        {
            if (l == null) return;
            lock (gate) outp.AppendLine(l);
            onLine?.Invoke(l);
        }
        p.OutputDataReceived += (_, e) => Got(e.Data);
        p.ErrorDataReceived += (_, e) => Got(e.Data);
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(true); } catch (Exception) { }
            return (-999, outp.ToString());
        }
        p.WaitForExit();
        return (p.ExitCode, outp.ToString());
    }

    /// <summary>A Python 3.10+ interpreter on this computer.</summary>
    public static List<string>? FindPython()
    {
        var cands = new List<List<string>> { new() { "py", "-3.12" }, new() { "py", "-3.11" }, new() { "py", "-3.10" }, new() { "py", "-3" }, new() { "python" }, new() { "python3" } };
        foreach (var c in cands)
        {
            try
            {
                var (code, o) = RunProcess(c[0], c.Skip(1).Append("-c").Append("import sys;print(sys.version_info[0]*100+sys.version_info[1])"));
                if (code == 0 && int.TryParse(o.Trim().Split('\n').Last().Trim(), out var v) && v >= 310) return c;
            }
            catch (Exception) { } // not installed: Process.Start throws
        }
        return null;
    }

    static void Log_(string name, string line)
    {
        var job = Jobs.GetOrAdd(name, _ => new JsonObject { ["state"] = "running", ["log"] = new JsonArray() });
        lock (job)
        {
            var log = job.ArrOf("log");
            log.Add(line.TrimEnd());
            while (log.Count > 40) log.RemoveAt(0);
            job["log"] = log.DeepClone();
        }
    }

    /// <summary>Copy only the skill sub-folder out of a repository zip (or a zip of the skill itself).</summary>
    public static string ExtractSkill(string zipPath, string name)
    {
        var sub = Known.TryGetValue(name, out var k) ? k.Subdir : "";
        var target = SkillDir(name);
        using var z = ZipFile.OpenRead(zipPath);
        string? prefix = null;
        foreach (var e in z.Entries)
        {
            var n = e.FullName.Replace('\\', '/');
            if (!n.EndsWith("SKILL.md")) continue;
            if (sub == "" || n.EndsWith(sub + "/SKILL.md") || n.Count(c => c == '/') <= 1)
            {
                prefix = n[..^"SKILL.md".Length];
                break;
            }
        }
        if (prefix == null) throw new InvalidDataException("SKILL.md not found in the zip");
        var tmp = Path.Combine(Path.GetTempPath(), "skill-" + Guid.NewGuid().ToString("N"));
        foreach (var e in z.Entries)
        {
            var n = e.FullName.Replace('\\', '/');
            if (!n.StartsWith(prefix) || n.EndsWith('/')) continue;
            var rel = n[prefix.Length..];
            if (rel.Split('/').Contains("..")) continue;
            var dest = Path.Combine(tmp, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            e.ExtractToFile(dest, true);
        }
        if (Directory.Exists(target)) Directory.Delete(target, true);
        MoveDir(tmp, target);
        return target;
    }

    static void MoveDir(string src, string dst)
    {
        try { Directory.Move(src, dst); }
        catch (IOException) // across volumes (temp on another drive)
        {
            CopyDir(src, dst);
            Directory.Delete(src, true);
        }
    }

    static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var f in Directory.GetFiles(src)) File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
        foreach (var d in Directory.GetDirectories(src))
        {
            var n = Path.GetFileName(d);
            if (n is "__pycache__" or ".git") continue;
            CopyDir(d, Path.Combine(dst, n));
        }
    }

    public static string ExtractFromFolder(string folder, string name)
    {
        var target = SkillDir(name);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        CopyDir(folder, target);
        return target;
    }

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    static string Download(string url, string name)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"skill-{Guid.NewGuid():N}.zip");
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("LessonDeckAgent");
        using var resp = Http.Send(req, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? 0, got = 0, last = 0;
        using var src = resp.Content.ReadAsStream();
        using var f = File.Create(tmp);
        var buf = new byte[1 << 16];
        int n;
        while ((n = src.Read(buf)) > 0)
        {
            f.Write(buf, 0, n);
            got += n;
            if (got - last > 5 << 20)
            {
                last = got;
                Log_(name, $"downloaded {got >> 20} MB" + (total > 0 ? $" / {total >> 20} MB" : ""));
            }
        }
        return tmp;
    }

    public static bool SetupEnv(string name, string indexUrl = PipIndex)
    {
        var req = Path.Combine(SkillDir(name), "requirements.txt");
        if (!File.Exists(req)) return true;
        var py = FindPython();
        if (py == null)
        {
            Log_(name, "NO_PYTHON");
            return false;
        }
        if (!File.Exists(VenvPython(name)))
        {
            Log_(name, "creating environment…");
            var (c, o) = RunProcess(py[0], py.Skip(1).Concat(["-m", "venv", EnvDir(name)]), timeoutMs: 300_000);
            if (c != 0) { Log_(name, "venv failed: " + o.Trim()); return false; }
        }
        Log_(name, "installing packages (this can take several minutes)…");
        var (code, _) = RunProcess(VenvPython(name), ["-m", "pip", "install", "--disable-pip-version-check", "-i", indexUrl, "-r", req],
            timeoutMs: 3_600_000, onLine: l => { if (l.StartsWith("Collecting") || l.StartsWith("Successfully") || l.StartsWith("ERROR")) Log_(name, l); });
        var ok = code == 0;
        File.WriteAllText(Path.Combine(SkillDir(name), ".lda.json"), J.Dump(new JsonObject { ["env_ok"] = ok, ["python"] = string.Join(" ", py) }));
        return ok;
    }

    /// <summary>Install a skill in the background. source: local zip, local folder, URL, or "" for the default URLs.</summary>
    public static void Install(string name, string source = "", string indexUrl = PipIndex)
    {
        var job = new JsonObject { ["state"] = "running", ["log"] = new JsonArray() };
        Jobs[name] = job;
        Task.Run(() =>
        {
            try
            {
                if (source != "" && !source.StartsWith("http") && Directory.Exists(source)) ExtractFromFolder(source, name);
                else if (source != "" && !source.StartsWith("http") && File.Exists(source)) ExtractSkill(source, name);
                else
                {
                    var urls = source != "" ? [source] : Known.TryGetValue(name, out var k) ? k.Urls : [];
                    Exception? last = null;
                    foreach (var u in urls)
                    {
                        try
                        {
                            Log_(name, "downloading " + u);
                            var zip = Download(u, name);
                            ExtractSkill(zip, name);
                            try { File.Delete(zip); } catch (IOException) { }
                            last = null;
                            break;
                        }
                        catch (Exception e) { last = e; Log_(name, "failed: " + e.Message); }
                    }
                    if (last != null) throw last;
                    if (urls.Length == 0) throw new InvalidOperationException("no download address");
                }
                Log_(name, "skill files installed");
                var ok = SetupEnv(name, indexUrl);
                job["state"] = ok ? "done" : "error";
            }
            catch (Exception e)
            {
                Log_(name, $"ERROR {e.GetType().Name}: {e.Message}");
                job["state"] = "error";
                Log.Write($"skill install {name}: {e}");
            }
        });
    }

    // ---------------- running ----------------
    public static JsonObject RunScript(string name, string script, List<string> args, string cwd, int timeout = 300)
    {
        var d = Path.GetFullPath(SkillDir(name));
        var p = Path.GetFullPath(Path.IsPathRooted(script) ? script : Path.Combine(d, script));
        if (!Tools.Ctx.Under(p, d) || !p.EndsWith(".py") || !File.Exists(p))
            return new JsonObject { ["error"] = $"Only existing .py scripts inside the skill can be run: {script}" };
        var venv = VenvPython(name);
        List<string>? exe = File.Exists(venv) ? [venv] : FindPython();
        if (exe == null) return new JsonObject { ["error"] = "No Python 3.10+ found on this computer." };
        Directory.CreateDirectory(cwd);
        timeout = Math.Clamp(timeout, 30, 900);
        var stdout = new StringBuilder();
        var (code, all) = RunProcess(exe[0], exe.Skip(1).Append(p).Concat(args), cwd, timeout * 1000,
            env: new() { ["PYTHONIOENCODING"] = "utf-8", ["PYTHONUTF8"] = "1" });
        if (code == -999) return new JsonObject { ["error"] = $"Timed out after {timeout}s" };
        var tail = all.Length > 4000 ? all[^4000..] : all;
        return new JsonObject { ["exit_code"] = code, ["output"] = tail };
    }
}
