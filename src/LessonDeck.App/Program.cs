using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LessonDeck.Lessons;
using LessonDeck.Server;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace LessonDeck.App;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("unhandled: " + e.ExceptionObject);
        var i = Array.IndexOf(args, "--run-task");
        if (i >= 0) // started by Windows Task Scheduler: no window
        {
            var id = i + 1 < args.Length ? args[i + 1] : "nightly";
            Log.Write($"scheduled run {id} started");
            var rec = Runner.RunTask(id);
            Log.Write($"scheduled run {id}: {J.Dump(rec)}");
            return 0;
        }
        bool smoke = args.Contains("--smoke");
        Mutex? single = null;
        if (!smoke)
        {
            single = new Mutex(true, "LessonDeckAgent-UI-" + Environment.UserName, out bool first);
            if (!first)
            {
                MessageBox.Show("备课助手已经在运行了，请在任务栏里找到它的窗口。\n\nLesson Deck Agent is already running; look for its window in the taskbar.",
                    "备课助手 · Lesson Deck Agent", MessageBoxButton.OK, MessageBoxImage.Information);
                return 0;
            }
        }
        Log.Write($"start v{Api.Version} {Environment.OSVersion} exe={Environment.ProcessPath}");
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        app.DispatcherUnhandledException += (_, e) =>
        {
            Log.Write("ui error: " + e.Exception);
            e.Handled = true;
            if (!smoke) MessageBox.Show("出错了：" + e.Exception.Message + "\n\n日志 / log: " + Log.PathOf, "备课助手", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        var code = app.Run(new MainWindow(smoke));
        GC.KeepAlive(single);
        return code;
    }
}

/// <summary>The app window: a warm splash first (so the teacher sees it start at once), then the UI in WebView2.</summary>
public sealed class MainWindow : Window, INativeHost
{
    static readonly Color Cream = Color.FromRgb(0xFB, 0xF6, 0xEE), Ink = Color.FromRgb(0x3B, 0x2F, 0x27), Clay = Color.FromRgb(0xD9, 0x6C, 0x3F);
    readonly bool _smoke;
    readonly Grid _root = new();
    readonly StackPanel _splash = new() { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
    readonly TextBlock _status = new() { FontSize = 15, Foreground = new SolidColorBrush(Color.FromRgb(0x8A, 0x75, 0x63)), HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
    readonly WebView2 _web = new() { Visibility = Visibility.Hidden };
    Api? _api;
    string _url = "";

    public MainWindow(bool smoke)
    {
        _smoke = smoke;
        Title = "备课助手 · Lesson Deck Agent";
        Width = 1320; Height = 860; MinWidth = 960; MinHeight = 640;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Cream);
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        try { Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/app.ico")); } catch (Exception) { }

        _splash.Children.Add(new Border
        {
            Width = 76, Height = 76, CornerRadius = new CornerRadius(20), Background = new SolidColorBrush(Clay), HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock { Text = "备", FontSize = 40, FontWeight = FontWeights.Bold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        });
        _splash.Children.Add(new TextBlock { Text = "备课助手", FontSize = 30, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Ink), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0) });
        _splash.Children.Add(new TextBlock { Text = "Lesson Deck Agent", FontSize = 15, Foreground = new SolidColorBrush(Ink), Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center });
        _status.Text = "正在启动… Starting…";
        _splash.Children.Add(_status);
        _splash.Children.Add(new ProgressBar { IsIndeterminate = true, Width = 220, Height = 4, Margin = new Thickness(0, 16, 0, 0), Foreground = new SolidColorBrush(Clay), Background = new SolidColorBrush(Color.FromRgb(0xF0, 0xE4, 0xD4)), BorderThickness = new Thickness(0) });
        _root.Children.Add(_web);
        _root.Children.Add(_splash);
        Content = _root;
        Loaded += async (_, _) => await StartAsync();
        Closed += (_, _) => { Log.Write("window closed"); Environment.Exit(0); };
    }

    void Smoke(string line)
    {
        if (!_smoke) return;
        File.AppendAllText("smoke.log", line + Environment.NewLine);
    }

    async Task StartAsync()
    {
        try
        {
            if (_smoke) File.WriteAllText("smoke.log", "");
            Smoke("window shown");
            _api = await Task.Run(() =>
            {
                var api = new Api { Native = this };
                api.Start(8765);
                return api;
            });
            _url = $"http://127.0.0.1:{_api.Port}/";
            Log.Write("server at " + _url);
            Smoke("server ok " + _url);

            string version;
            try { version = CoreWebView2Environment.GetAvailableBrowserVersionString(); }
            catch (WebView2RuntimeNotFoundException) { NoWebView2(); return; }
            Smoke("webview2 runtime " + version);
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Settings.DataDir(), "webview2"));
            await _web.EnsureCoreWebView2Async(env);
            var core = _web.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDevToolsEnabled = Environment.GetEnvironmentVariable("LESSON_AGENT_DEVTOOLS") == "1";
            core.NewWindowRequested += (_, e) => { e.Handled = true; OpenExternal(e.Uri); };
            core.NavigationStarting += (_, e) =>
            {
                if (!e.Uri.StartsWith(_url, StringComparison.OrdinalIgnoreCase) && !e.Uri.StartsWith("about:")) { e.Cancel = true; OpenExternal(e.Uri); }
            };
            core.ProcessFailed += (_, e) => Log.Write("webview2 process failed: " + e.ProcessFailedKind);
            _web.NavigationCompleted += async (_, e) =>
            {
                if (!e.IsSuccess) { _status.Text = "界面加载失败 / The page failed to load: " + e.WebErrorStatus; Log.Write("navigation failed " + e.WebErrorStatus); return; }
                _web.Visibility = Visibility.Visible;
                _splash.Visibility = Visibility.Collapsed;
                Smoke("page loaded");
                if (_smoke) await SmokeCheckAsync();
            };
            Smoke("webview2 ready");
            _web.Source = new Uri(_url);
        }
        catch (Exception e)
        {
            Log.Write("start failed: " + e);
            Smoke("FAIL " + e.GetType().Name + ": " + e.Message);
            _status.Text = "启动失败 / Failed to start:\n" + e.Message + "\n\n" + Log.PathOf;
            if (_smoke) Environment.Exit(1);
        }
    }

    /// <summary>CI check: the page script ran and built the UI.</summary>
    async Task SmokeCheckAsync()
    {
        for (int k = 0; k < 60; k++)
        {
            var r = await _web.CoreWebView2.ExecuteScriptAsync("window.__ready===true && !!document.querySelector('#send') ? 'yes' : 'no'");
            if (r.Contains("yes")) { Smoke("ui ready"); Smoke("OK"); Environment.Exit(0); }
            await Task.Delay(500);
        }
        Smoke("FAIL ui did not become ready");
        Environment.Exit(1);
    }

    void NoWebView2()
    {
        Log.Write("WebView2 runtime not found");
        Smoke("FAIL no WebView2 runtime");
        _status.Text = "这台电脑缺少 Microsoft Edge WebView2 组件（Windows 11 自带，部分 Windows 10 没有）。\n请安装后重新打开；也可以先在浏览器里使用。\n\nThis computer needs the Microsoft Edge WebView2 Runtime.";
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) };
        var get = new Button { Content = "下载 WebView2 / Get WebView2", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(6) };
        get.Click += (_, _) => OpenExternal("https://go.microsoft.com/fwlink/p/?LinkId=2124703");
        var browser = new Button { Content = "在浏览器中打开 / Open in browser", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(6) };
        browser.Click += (_, _) => OpenExternal(_url);
        row.Children.Add(get);
        row.Children.Add(browser);
        _splash.Children.Add(row);
        if (_smoke) Environment.Exit(1);
    }

    static void OpenExternal(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) { Log.Write("open failed: " + e.Message); }
    }

    // ---------------- native pickers, called from the local server's thread ----------------
    T OnUi<T>(Func<T> f) => Dispatcher.Invoke(f);

    public List<string> PickFiles() => OnUi(() =>
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true, Title = "选择资料 / Choose files",
            Filter = "Lesson materials|*.txt;*.md;*.docx;*.pdf;*.pptx;*.png;*.jpg;*.jpeg|All files|*.*",
        };
        return dlg.ShowDialog(this) == true ? Api.CopyIntoUploads(dlg.FileNames) : [];
    });

    public string PickFolder() => OnUi(() =>
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择备课文件夹 / Choose the lesson folder" };
        return dlg.ShowDialog(this) == true ? dlg.FolderName : "";
    });

    public string PickZip() => OnUi(() =>
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Zip|*.zip|All files|*.*" };
        return dlg.ShowDialog(this) == true ? dlg.FileName : "";
    });
}
