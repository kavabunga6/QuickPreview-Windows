using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using QuickPreview;
using Browser = Microsoft.Web.WebView2.Wpf.WebView2CompositionControl;

internal static class MixedProgram
{
    private static readonly List<string> Checks = new();
    private static readonly List<string> Errors = new();
    private static int _exit;
    private static string _output = null!;

    [STAThread]
    private static int Main(string[] args)
    {
        _output = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "artifacts"));
        Directory.CreateDirectory(_output);
        var application = new App(); application.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        application.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), application, startup);
        application.DispatcherUnhandledException += (_, error) => { Errors.Add(error.Exception.ToString()); error.Handled = true; };
        application.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await Run(application, !args.Contains("--csharp", StringComparer.Ordinal)); }
            catch (Exception error) { Errors.Add(error.ToString()); Console.Error.WriteLine(error); _exit = 1; }
            finally
            {
                File.WriteAllText(Path.Combine(_output, "report.json"), JsonSerializer.Serialize(new { Passed = _exit == 0 && Errors.Count == 0, Checks, Errors,
                    Scope = "Real WPF content/rapid selection/model framing; no Explorer foreground, navigation keys or z-order assertions." }, new JsonSerializerOptions { WriteIndented = true }));
                if (Errors.Count > 0) _exit = 1;
                application.Shutdown(); Dispatcher.ExitAllFrames();
            }
        }));
        Dispatcher.Run(); return _exit;
    }

    private static async Task Run(App app, bool useRust)
    {
        if (!useRust) Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", Path.Combine(_output, "intentionally-absent-worker.exe"));
        else if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER")))
            throw new InvalidOperationException("Set QUICKPREVIEW_RUST_WORKER to the release worker.");
        var fixtureDirectory = Path.Combine(_output, "fixtures-" + Guid.NewGuid().ToString("N"));
        var files = Fixtures.Create(fixtureDirectory);
        Helper("OffsetExchangeFixtures").Invoke(null, new object[] { files });
        var window = new MainWindow(); app.MainWindow = window;
        Field(typeof(App), "_previewWindow").SetValue(app, window);
        CoreWebView2Environment.SetLoaderDllFolderPath(AppContext.BaseDirectory);
        var profile = Path.Combine(Path.GetTempPath(), "QPRustUi", Guid.NewGuid().ToString("N"));
        Console.WriteLine("BACKEND=" + (useRust ? "Rust" : "C# baseline") + "; WebView profile=" + profile);
        Field(typeof(MainWindow), "_webEnvironmentTask").SetValue(window,
            CoreWebView2Environment.CreateAsync(userDataFolder: profile));
        var pdf = Control<Browser>(window, "PdfWebView");
        foreach (var name in new[] { "PdfWebView", "ModelWebView", "SpreadsheetWebView" })
        {
            if (window.FindName(name) is not Browser browser) continue;
            browser.CoreWebView2InitializationCompleted += (_, ready) =>
            {
                if (!ready.IsSuccess) { Console.WriteLine("BROWSER INIT FAILED " + name + ": " + ready.InitializationException); return; }
                browser.CoreWebView2.ProcessFailed += (_, failed) => Console.WriteLine($"BROWSER PROCESS FAILED {name}: {failed.ProcessFailedKind}; reason={failed.Reason}; exit={failed.ExitCode}");
            };
        }
        pdf.CoreWebView2InitializationCompleted += (_, ready) =>
        {
            if (!ready.IsSuccess) return;
            pdf.CoreWebView2.NavigationCompleted += (_, navigation) =>
            {
                if (navigation.IsSuccess && Uri.TryCreate(pdf.CoreWebView2.Source, UriKind.Absolute, out var uri) && uri.IsFile)
                    typeof(Program).GetField("_lastSuccessfulPdfSource", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, uri.LocalPath);
            };
        };
        var visibleDrops = 0; var nativeHides = 0; var nativeShows = 0; var track = false;
        window.IsVisibleChanged += (_, changed) => { if (track && !(bool)changed.NewValue) visibleDrops++; };
        window.SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)?.AddHook(
            (IntPtr handle, int message, IntPtr wparam, IntPtr lparam, ref bool handled) =>
            { if (track && message == 0x0018) { if (wparam == IntPtr.Zero) nativeHides++; else nativeShows++; } return IntPtr.Zero; });
        try
        {
            // A plain archive establishes the real visible WPF host before cold
            // WebView initialization; this test targets updates of an open preview.
            window.ShowPreview(files[1].Path, activateWindow: false); await Ready(window, files[1]);
            window.Width = 800; window.Height = 560; window.Left = 140; window.Top = 110; window.UpdateLayout();
            await Task.Delay(50); var handle = new WindowInteropHelper(window).Handle;
            Check(Native.GetWindowRect(handle, out var bounds), "Initial WPF/native bounds available."); track = true;
            foreach (var target in new[] { 0, 2, 5, 6, 4 })
            {
                foreach (var index in new[] { 7, 8, 9, 10, 11, 12, 13, 0, 1, 2, 3, 4, 5, 6, target })
                {
                    Update(window, files[index].Path); await Task.Delay(20);
                    Check(window.IsVisible && new WindowInteropHelper(window).Handle == handle, "Rapid update preserves visible window/HWND.", quiet: true);
                    Check(Native.GetWindowRect(handle, out var current) && current.Equals(bounds), "Rapid update preserves window position/size.", quiet: true);
                }
                var fingerprint = await Ready(window, files[target]);
                await Task.Delay(500);
                var settled = await (Task<string?>)Helper("ContentFingerprintAsync").Invoke(null, new object[] { window, files[target] })!;
                Check(fingerprint == settled, Path.GetExtension(files[target].Path) + ": latest actual content survives stale callbacks.");
            }
            Check(visibleDrops == 0 && nativeHides == 0 && nativeShows == 0, "Mixed rapid updates never hide/show or recreate the preview window.");
            Check(Errors.Count == 0, "No unhandled dispatcher errors from canceled/stale operations.");
            Console.WriteLine($"PASS: {Checks.Count} mixed UI assertions plus existing PDF/archive/model semantic and framing checks.");
        }
        catch (Exception error) { Console.Error.WriteLine("PRIMARY TEST FAILURE: " + error); throw; }
        finally
        {
            track = false;
            try { window.HidePreview(); window.Close(); }
            catch (Exception error) { Errors.Add("Window cleanup: " + error); }
        }
    }
    private static async Task<string> Ready(MainWindow window, FixtureFile fixture)
    {
        var timer = Stopwatch.StartNew();
        var fingerprint = await ((Task<string>)Helper("WaitForContentAsync").Invoke(null, new object[] { window, fixture })!).WaitAsync(TimeSpan.FromSeconds(45));
        Console.WriteLine($"READY {Path.GetFileName(fixture.Path)}: {timer.ElapsedMilliseconds}ms; {fingerprint}");
        return fingerprint;
    }
    private static void Update(MainWindow window, string path) => typeof(MainWindow).GetMethod("UpdatePreviewFromExplorer", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, new object[] { path });
    private static MethodInfo Helper(string method) => typeof(Program).GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic)!;
    private static FieldInfo Field(Type owner, string name) => owner.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static T Control<T>(MainWindow window, string name) where T : FrameworkElement => (T)window.FindName(name);
    private static void Check(bool value, string message, bool quiet = false)
    { if (!value) throw new InvalidOperationException(message); Checks.Add(message); if (!quiet) Console.WriteLine("PASS: " + message); }
}
