using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuickPreview;

internal static class Program
{
    private const BindingFlags Methods = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly string Output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../artifacts"));
    private static readonly string LogPath = Path.Combine(AppContext.BaseDirectory, "preview-timings.jsonl");
    private static readonly List<string> Checks = new(), Errors = new();
    private static MainWindow? _window;
    private static int _exit;

    [STAThread]
    private static int Main(string[] args)
    {
        Environment.SetEnvironmentVariable("QUICKPREVIEW_DEBUG_LOGS", "1");
        Directory.CreateDirectory(Output);
        var application = new App(); application.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", Methods)!;
        application.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), application, startup);
        application.DispatcherUnhandledException += (_, error) => { Errors.Add(error.Exception.ToString()); error.Handled = true; _exit = 1; };
        application.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await RunAsync(application, args.Contains("--expect-release", StringComparer.Ordinal)); }
            catch (Exception error) { Errors.Add(error.ToString()); Console.Error.WriteLine(error); _exit = 1; }
            finally
            {
                try
                {
                    _window?.HidePreview();
                    if (_window is not null) typeof(MainWindow).GetMethod("StopOriginLifetimeMonitoring", Methods)!.Invoke(_window, null);
                }
                catch (Exception error) { Errors.Add(error.ToString()); _exit = 1; }
                Environment.SetEnvironmentVariable("QUICKPREVIEW_TEST_THEME", null);
                File.WriteAllText(Path.Combine(Output, args.Contains("--expect-release") ? "release-result.json" : "debug-result.json"),
                    JsonSerializer.Serialize(new { Passed = _exit == 0 && Errors.Count == 0, Checks, Errors }, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine($"Debug timing: {Checks.Count} checks; errors={Errors.Count}");
                application.Shutdown(); Dispatcher.ExitAllFrames();
            }
        }));
        Dispatcher.Run(); return _exit;
    }

    private static async Task RunAsync(App app, bool release)
    {
        var id = Guid.NewGuid().ToString("N")[..8];
        var fixtures = Path.Combine(Output, "fixtures", id); Directory.CreateDirectory(fixtures);
        var good = Png(fixtures, id + "-ready.png", Color.FromRgb(32, 99, 173));
        var a = Png(fixtures, id + "-superseded-a.png", Color.FromRgb(190, 60, 35));
        var b = Png(fixtures, id + "-superseded-b.png", Color.FromRgb(30, 180, 90));
        var c = Png(fixtures, id + "-latest-c.png", Color.FromRgb(100, 50, 180));
        var pending = Png(fixtures, id + "-hidden.png", Colors.DarkSlateBlue);
        var corrupt = Path.Combine(fixtures, id + "-corrupt.png"); File.WriteAllText(corrupt, "Original invalid PNG fixture.");
        var previousLogLength = File.Exists(LogPath) ? new FileInfo(LogPath).Length : 0;
        _window = new MainWindow(); app.MainWindow = _window;
        await ShowAsync(good);

        if (release)
        {
            await Task.Delay(150);
            Check(_window.FindName("DebugTimingBadge") is null && _window.FindName("DebugTimingText") is null,
                "Release preview contains no diagnostic UI objects or registered names.");
            var assembly = typeof(App).Assembly;
            Check(assembly.GetType("QuickPreview.PreviewDebugLog") is null && assembly.GetType("QuickPreview.PreviewDebugTimingEntry") is null,
                "Release assembly contains no timing logger or serialized timing-entry type.");
            Check(typeof(MainWindow).GetNestedType("DebugPreviewTiming", Methods) is null &&
                !typeof(MainWindow).GetFields(Methods).Any(field => field.Name.StartsWith("_debug", StringComparison.Ordinal)) &&
                typeof(App).GetField("_debugSelectionEventAt", Methods) is null,
                "Release contains no timing session, fields, timers or Explorer diagnostic state.");
            var stubs = typeof(MainWindow).GetMethods(Methods | BindingFlags.DeclaredOnly).Where(method => method.Name.StartsWith("Debug", StringComparison.Ordinal)).ToArray();
            Check(stubs.Length > 0 && stubs.All(method => method.GetMethodBody()!.GetILAsByteArray()!.All(opcode => opcode is 0x00 or 0x2a)),
                "Release diagnostic entry points are empty stubs without operational code.");
            Check((File.Exists(LogPath) ? new FileInfo(LogPath).Length : 0) == previousLogLength, "Release preview writes no debug timing log.");
            return;
        }

        await WaitAsync(() => HasRow(good, "ready"), "first ready timing record");
        var first = Row(good, "ready");
        Check(Control<Border>("DebugTimingBadge").IsVisible, "Debug timing panel appears over a real prepared image.");
        Check(Regex.Matches(Control<TextBlock>("DebugTimingText").Text, @"\d+(?:[,.]\d+)?\s*мс").Count >= 2,
            "Timing text includes preparation and observed frame values in milliseconds.");
        Check(first.GetProperty("PreparationMs").GetDouble() >= 0 && first.GetProperty("FrameMs").GetDouble() >= first.GetProperty("PreparationMs").GetDouble(),
            "Frame timing follows preparation and uses non-negative durations.");
        Check(first.GetProperty("WaitMs").GetDouble() >= 0 && first.GetProperty("FileMs").GetDouble() >= 0 && first.GetProperty("ProcessingMs").GetDouble() >= 0,
            "Preparation stages contain bounded non-negative measurements.");
        Check(first.GetProperty("FrameObservation").GetString()!.Contains("proxy", StringComparison.OrdinalIgnoreCase),
            "Log identifies WPF composition as a frame proxy.");
        Check(first.GetProperty("FileId").GetString() == FileId(good) && !first.GetRawText().Contains(Path.GetFileName(good)) && !first.GetRawText().Contains(fixtures, StringComparison.OrdinalIgnoreCase),
            "Timing log contains no filename or private folder path.");

        var gate = (SemaphoreSlim)typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker", true)!.GetProperty("WorkerGate", Methods)!.GetValue(null)!;
        await gate.WaitAsync();
        try
        {
            Update(a); await Task.Delay(20); Update(b); await Task.Delay(20);
            typeof(MainWindow).GetMethod("DebugNoteExplorerSelection", Methods)!.Invoke(_window,
                new object[] { c, Stopwatch.GetTimestamp() - Stopwatch.Frequency / 20 });
            Update(c); await Task.Delay(100);
        }
        finally { gate.Release(); }
        await WaitImageAsync(c); await WaitAsync(() => HasRow(c, "ready"), "latest C timing record");
        var latestText = Control<TextBlock>("DebugTimingText").Text;
        await Task.Delay(200);
        Check(!HasRow(a, "ready") && !HasRow(b, "ready"), "Canceled A and B cannot write successful timing records.");
        Check(HasRow(c, "ready") && Control<TextBlock>("DebugTimingText").Text == latestText,
            "Late callbacks preserve the latest file's timing panel.");
        Check((string?)typeof(MainWindow).GetField("_currentPath", Methods)!.GetValue(_window) == c,
            "Timing and actual preview finish on the same latest path.");
        var explorer = Row(c, "ready");
        Check(explorer.GetProperty("ExplorerToFrameMs").GetDouble() >= explorer.GetProperty("FrameMs").GetDouble() &&
            Control<TextBlock>("DebugTimingText").Text.Contains("Проводник", StringComparison.Ordinal),
            "An observed Explorer timestamp produces a separate complete event-to-frame duration.");

        var type = typeof(App).Assembly.GetType("QuickPreview.ThemeService", true)!;
        using (var theme = (IDisposable)Activator.CreateInstance(type, nonPublic: true)!)
        {
            type.GetMethod("RegisterWindow")!.Invoke(theme, new object[] { _window });
            foreach (var name in new[] { "light", "dark" })
            foreach (var width in new[] { 520d, 1000d })
            foreach (var scale in new[] { 1d, 1.25d })
            {
                Environment.SetEnvironmentVariable("QUICKPREVIEW_TEST_THEME", name);
                type.GetMethod("ApplyTheme", Methods)!.Invoke(theme, null);
                _window.Width = width; _window.Height = 500;
                var text = Control<TextBlock>("DebugTimingText"); var oldSize = text.FontSize; text.FontSize = oldSize * scale;
                try
                {
                    await SettleAsync();
                    var badge = Control<Border>("DebugTimingBadge"); var host = Control<Border>("PreviewContentHost");
                    var bounds = badge.TransformToAncestor(host).TransformBounds(new Rect(badge.RenderSize));
                    Check(bounds.Left >= 0 && bounds.Top >= 0 && bounds.Right <= host.ActualWidth + 1 && bounds.Bottom <= host.ActualHeight + 1,
                        $"Timing panel fits {name}/{width:0}/{scale * 100:0}.");
                    var textBounds = text.TransformToAncestor(badge).TransformBounds(new Rect(text.RenderSize));
                    Check(textBounds.Left >= 0 && textBounds.Top >= 0 && textBounds.Right <= badge.ActualWidth + 1 && textBounds.Bottom <= badge.ActualHeight + 1 && text.ActualHeight >= text.DesiredSize.Height - 1,
                        $"Timing labels remain fully contained at {name}/{width:0}/{scale * 100:0}.");
                    Check(!badge.IsHitTestVisible && !text.IsHitTestVisible, "Overlay does not intercept image pan/zoom input.");
                    Capture(Path.Combine(Output, $"timing-{name}-{width:0}-{scale * 100:0}.png"));
                }
                finally { text.FontSize = oldSize; }
            }
        }

        _window.ShowPreview(corrupt, activateWindow: false);
        await WaitAsync(() => Control<Grid>("ErrorView").IsVisible && HasRow(corrupt, "error"), "failed preview timing");
        Check(Control<Border>("DebugTimingBadge").IsVisible && Control<TextBlock>("DebugTimingText").Text.Contains("ошибка", StringComparison.OrdinalIgnoreCase),
            "Failed preparation is visibly labeled as an error.");
        Check(!HasRow(corrupt, "ready"), "Failed input cannot be reported as successfully ready.");

        await gate.WaitAsync();
        try { Update(pending); await Task.Delay(30); _window.HidePreview(); }
        finally { gate.Release(); }
        await Task.Delay(200);
        Check(!_window.IsVisible && Control<Border>("DebugTimingBadge").Visibility == Visibility.Collapsed,
            "Hiding a pending preview removes the timing overlay.");
        Check(!HasRow(pending, "ready"), "A hidden pending request cannot produce a stale frame record.");
        Check(Errors.Count == 0, "No asynchronous WPF timing errors occurred.");
    }

    private static void Update(string path) => typeof(MainWindow).GetMethod("UpdatePreviewFromExplorer", Methods)!.Invoke(_window, new object[] { path });
    private static async Task ShowAsync(string path) { _window!.ShowPreview(path, activateWindow: false); await WaitImageAsync(path); }
    private static Task WaitImageAsync(string path) => WaitAsync(() => Control<Grid>("ImageView").IsVisible && Control<Image>("PreviewImage").Source is BitmapSource &&
        Control<TextBlock>("FileNameText").Text == Path.GetFileName(path), "requested prepared image");
    private static T Control<T>(string name) where T : FrameworkElement => (T)_window!.FindName(name);
    private static string FileId(string path) => (string)typeof(MainWindow).GetMethod("DebugFileId", Methods)!.Invoke(null, new object[] { path })!;
    private static bool HasRow(string path, string status) => Rows().Any(row => row.GetProperty("FileId").GetString() == FileId(path) && row.GetProperty("Status").GetString() == status);
    private static JsonElement Row(string path, string status) => Rows().Last(row => row.GetProperty("FileId").GetString() == FileId(path) && row.GetProperty("Status").GetString() == status);
    private static IReadOnlyList<JsonElement> Rows()
    {
        var rows = new List<JsonElement>(); if (!File.Exists(LogPath)) return rows;
        using var file = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        while (reader.ReadLine() is { } line)
        {
            try { using var json = JsonDocument.Parse(line); rows.Add(json.RootElement.Clone()); }
            catch (JsonException) { }
        }
        return rows;
    }
    private static async Task WaitAsync(Func<bool> ready, string name)
    {
        var clock = Stopwatch.StartNew();
        while (!ready()) { if (clock.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException(name); await Task.Delay(15); }
    }
    private static async Task SettleAsync() { _window!.UpdateLayout(); await _window.Dispatcher.InvokeAsync(_window.UpdateLayout, DispatcherPriority.ApplicationIdle); await Task.Delay(60); }
    private static void Check(bool success, string label) { if (!success) throw new InvalidDataException(label); Checks.Add(label); Console.WriteLine("PASS: " + label); }
    private static string Png(string folder, string name, Color color)
    {
        var bytes = new byte[96 * 64 * 4];
        for (var index = 0; index < bytes.Length; index += 4) { bytes[index] = color.B; bytes[index + 1] = color.G; bytes[index + 2] = color.R; bytes[index + 3] = 255; }
        var bitmap = BitmapSource.Create(96, 64, 96, 96, PixelFormats.Bgra32, null, bytes, 96 * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var path = Path.Combine(folder, name); using var stream = File.Create(path); encoder.Save(stream); return path;
    }
    private static void Capture(string path)
    {
        var content = (FrameworkElement)_window!.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path); encoder.Save(stream);
    }
}
