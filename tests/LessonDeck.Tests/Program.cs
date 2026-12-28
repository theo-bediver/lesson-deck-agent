using System.Diagnostics;
using System.Reflection;

namespace LessonDeck.Tests;

[AttributeUsage(AttributeTargets.Method)]
public sealed class TestAttribute : Attribute;

public sealed class AssertException(string message) : Exception(message);

public static class Assert
{
    public static void True(bool cond, string what = "")
    {
        if (!cond) throw new AssertException("expected true: " + what);
    }

    public static void Equal<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new AssertException($"{what} expected <{expected}> but got <{actual}>");
    }

    public static void Contains(string needle, string hay, string what = "")
    {
        if (!hay.Contains(needle)) throw new AssertException($"{what} expected to contain <{needle}> in <{(hay.Length > 400 ? hay[..400] + "…" : hay)}>");
    }
}

/// <summary>Runs every [Test] method; each test gets its own empty data folder (LESSON_AGENT_HOME).</summary>
public static class Program
{
    public static string Tmp { get; private set; } = "";

    public static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "fake-mcp-server") return FakeMcpServer.Run(); // child process for McpTests
        if (args.FirstOrDefault() == "serve") // dev: run the UI on a fixed port with the offline fake model
        {
            var api = new Server.Api { LlmFactory = _ => new FakeTeacherLlm() };
            api.Start(int.Parse(args.ElementAtOrDefault(1) ?? "8795"));
            Console.WriteLine("http://127.0.0.1:" + api.Port);
            Thread.Sleep(Timeout.Infinite);
        }
        var filter = args.FirstOrDefault() ?? "";
        var tests = typeof(Program).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<TestAttribute>() != null && (filter == "" || (m.DeclaringType!.Name + "." + m.Name).Contains(filter)))
            .OrderBy(m => m.DeclaringType!.Name).ThenBy(m => m.Name).ToList();
        int failed = 0;
        var root = Path.Combine(Path.GetTempPath(), "lda-tests-" + Guid.NewGuid().ToString("N")[..6]);
        foreach (var t in tests)
        {
            Tmp = Path.Combine(root, t.DeclaringType!.Name + "." + t.Name);
            Directory.CreateDirectory(Tmp);
            Environment.SetEnvironmentVariable("LESSON_AGENT_HOME", Path.Combine(Tmp, "home"));
            Environment.SetEnvironmentVariable("LESSON_AGENT_FAKE", null);
            var s = new Settings { Workspace = Path.Combine(Tmp, "ws"), ApiKey = "sk-test", Language = "zh" };
            s.Save();
            var sw = Stopwatch.StartNew();
            try
            {
                t.Invoke(null, null);
                Console.WriteLine($"PASS {t.DeclaringType.Name}.{t.Name} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (TargetInvocationException e)
            {
                failed++;
                Console.WriteLine($"FAIL {t.DeclaringType.Name}.{t.Name}: {e.InnerException}");
            }
        }
        Console.WriteLine($"{tests.Count - failed} passed, {failed} failed. Output under {root}");
        return failed == 0 ? 0 : 1;
    }
}
