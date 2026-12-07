using System.Diagnostics;
using System.Security;
using System.Text;
using System.Text.Json.Nodes;

namespace LessonDeck.Lessons;

/// <summary>
/// Windows Task Scheduler integration: register / remove / query the app's scheduled tasks.
/// Tasks are created from an XML definition so that missed runs (computer off or asleep) start as soon as possible,
/// and run only while the teacher is logged on (no password needed).
/// </summary>
public static class Scheduler
{
    public const string Folder = "LessonDeckAgent";
    public static readonly string[] Days = ["MON", "TUE", "WED", "THU", "FRI", "SAT", "SUN"];
    static readonly Dictionary<string, string> DayXml = new()
    {
        ["MON"] = "Monday", ["TUE"] = "Tuesday", ["WED"] = "Wednesday", ["THU"] = "Thursday", ["FRI"] = "Friday", ["SAT"] = "Saturday", ["SUN"] = "Sunday",
    };

    public static bool Supported => OperatingSystem.IsWindows();

    public static string TaskName(string id) => $"\\{Folder}\\{id}";

    /// <summary>The program the task starts: this exe with --run-task (no window).</summary>
    public static (string exe, string args, string cwd) CommandFor(string id)
    {
        var exe = Environment.ProcessPath ?? "LessonDeckAgent.exe";
        return (exe, $"--run-task {id}", Path.GetDirectoryName(exe) ?? "");
    }

    public static string BuildXml(Schedule s, string startDate = "2026-01-01")
    {
        var parts = (s.Time is { Length: > 0 } ? s.Time : "21:30").Split(':');
        int hh = int.TryParse(parts[0], out var h) ? Math.Clamp(h, 0, 23) : 21, mm = parts.Length > 1 && int.TryParse(parts[1], out var m) ? Math.Clamp(m, 0, 59) : 30;
        string trigger;
        if (s.Days is "" or "daily") trigger = "<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>";
        else
        {
            var picked = s.Days.Split(',').Where(DayXml.ContainsKey).DefaultIfEmpty("SUN");
            trigger = "<ScheduleByWeek><WeeksInterval>1</WeeksInterval><DaysOfWeek>" + string.Concat(picked.Select(d => $"<{DayXml[d]} />")) + "</DaysOfWeek></ScheduleByWeek>";
        }
        var (exe, args, cwd) = CommandFor(s.Id);
        string E(string x) => SecurityElement.Escape(x) ?? "";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Lesson Deck Agent scheduled lesson preparation ({E(s.Id)})</Description></RegistrationInfo>
              <Triggers>
                <CalendarTrigger>
                  <StartBoundary>{startDate}T{hh:00}:{mm:00}:00</StartBoundary>
                  <Enabled>true</Enabled>
                  {trigger}
                </CalendarTrigger>
              </Triggers>
              <Principals><Principal id="Author"><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>true</RunOnlyIfNetworkAvailable>
                <ExecutionTimeLimit>PT3H</ExecutionTimeLimit>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author">
                <Exec><Command>{E(exe)}</Command><Arguments>{E(args)}</Arguments><WorkingDirectory>{E(cwd)}</WorkingDirectory></Exec>
              </Actions>
            </Task>
            """;
    }

    static (int code, string output) Schtasks(params string[] args)
    {
        var psi = new ProcessStartInfo("schtasks") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30000)) { try { p.Kill(); } catch (Exception) { } return (-1, "timeout"); }
        return (p.ExitCode, (o.Result + e.Result).Trim());
    }

    public static JsonObject Register(Schedule s)
    {
        if (!Supported) return new JsonObject { ["ok"] = false, ["error"] = "Windows only" };
        if (!s.Enabled) return Remove(s.Id);
        var path = Path.Combine(Path.GetTempPath(), $"lda-{s.Id}-{Guid.NewGuid():N}.xml");
        File.WriteAllText(path, BuildXml(s), Encoding.Unicode);
        try
        {
            var (code, outp) = Schtasks("/Create", "/F", "/TN", TaskName(s.Id), "/XML", path);
            return new JsonObject { ["ok"] = code == 0, ["error"] = code == 0 ? "" : outp };
        }
        finally { try { File.Delete(path); } catch (IOException) { } }
    }

    public static JsonObject Remove(string id)
    {
        if (!Supported) return new JsonObject { ["ok"] = true };
        var (code, _) = Schtasks("/Delete", "/F", "/TN", TaskName(id));
        var (qcode, _) = Schtasks("/Query", "/TN", TaskName(id));
        return new JsonObject { ["ok"] = code == 0 || qcode != 0 };
    }

    /// <summary>Next run time and whether the task exists. Column positions are used because headers are localised.</summary>
    public static JsonObject Query(string id)
    {
        if (!Supported) return new JsonObject { ["exists"] = false };
        var (code, outp) = Schtasks("/Query", "/TN", TaskName(id), "/FO", "CSV", "/V");
        if (code != 0) return new JsonObject { ["exists"] = false };
        var lines = outp.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2) return new JsonObject { ["exists"] = true };
        var row = Csv(lines[1]);
        return new JsonObject { ["exists"] = true, ["next_run"] = row.ElementAtOrDefault(2) ?? "", ["status"] = row.ElementAtOrDefault(3) ?? "" };
    }

    static List<string> Csv(string line)
    {
        var res = new List<string>();
        var sb = new StringBuilder();
        bool q = false;
        foreach (var c in line.TrimEnd('\r'))
        {
            if (c == '"') q = !q;
            else if (c == ',' && !q) { res.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        res.Add(sb.ToString());
        return res;
    }
}

/// <summary>Best-effort desktop notifications (Windows toast through PowerShell). Never throws.</summary>
public static class Notify
{
    const string Ps = """
        [Windows.UI.Notifications.ToastNotificationManager, Windows.UI.Notifications, ContentType = WindowsRuntime] > $null
        $t = [Windows.UI.Notifications.ToastNotificationManager]::GetTemplateContent([Windows.UI.Notifications.ToastTemplateType]::ToastText02)
        $x = $t.GetElementsByTagName('text')
        $x.Item(0).AppendChild($t.CreateTextNode($env:LDA_TITLE)) > $null
        $x.Item(1).AppendChild($t.CreateTextNode($env:LDA_BODY)) > $null
        $n = [Windows.UI.Notifications.ToastNotification]::new($t)
        $id = '{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe'
        [Windows.UI.Notifications.ToastNotificationManager]::CreateToastNotifier($id).Show($n)
        """;

    public static void Toast(string title, string body)
    {
        Log.Write($"notify: {title} — {body}");
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var psi = new ProcessStartInfo("powershell") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-Command", Ps }) psi.ArgumentList.Add(a);
            psi.Environment["LDA_TITLE"] = title; // pass text via environment: no quoting issues
            psi.Environment["LDA_BODY"] = body;
            using var p = Process.Start(psi);
            p?.WaitForExit(20000);
        }
        catch (Exception e) { Log.Write("toast failed: " + e.Message); }
    }
}

/// <summary>Plain-text log in the data folder, for diagnosing problems on a teacher's computer.</summary>
public static class Log
{
    static readonly object Gate = new();
    public static string PathOf => System.IO.Path.Combine(Settings.DataDir(), "app.log");

    public static void Write(string msg)
    {
        try
        {
            lock (Gate)
            {
                var p = PathOf;
                if (File.Exists(p) && new FileInfo(p).Length > 2_000_000) File.Move(p, p + ".old", true);
                File.AppendAllText(p, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}\n");
            }
        }
        catch (Exception) { }
    }
}
