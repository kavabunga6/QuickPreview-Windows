using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuickPreview;

internal static class Program
{
    private const BindingFlags Methods = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly string Output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../artifacts"));
    private static readonly List<string> Checks = new();
    private static readonly ConcurrentQueue<string> Errors = new();
    private static readonly Type CacheType = typeof(App).Assembly.GetType("QuickPreview.RenderedPreviewCache", true)!;
    private static readonly Type Rust = typeof(App).Assembly.GetType("QuickPreview.RustPreviewBackend", true)!;
    private static readonly Type Priority = typeof(App).Assembly.GetType("QuickPreview.PreviewDecodePriority", true)!;
    private static MainWindow? _window;
    private static int _exit;
    private static object Cache => CacheType.GetField("Shared", Methods)!.GetValue(null)!;

    [STAThread]
    private static int Main()
    {
        Directory.CreateDirectory(Output);
        var application = new App(); application.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", Methods)!;
        application.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), application, startup);
        application.DispatcherUnhandledException += (_, error) =>
        { Errors.Enqueue(error.Exception.ToString()); error.Handled = true; _exit = 1; };
        TaskScheduler.UnobservedTaskException += (_, error) =>
        { Errors.Enqueue(error.Exception.ToString()); error.SetObserved(); _exit = 1; };
        application.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await RunAsync(application); }
            catch (Exception error) { Errors.Enqueue(error.ToString()); Console.Error.WriteLine(error); _exit = 1; }
            finally
            {
                try
                {
                    _window?.HidePreview();
                    if (_window is not null) typeof(MainWindow).GetMethod("StopOriginLifetimeMonitoring", Methods)!.Invoke(_window, null);
                    Priority.GetMethod("CancelBackground", Methods)!.Invoke(null, null);
                }
                catch (Exception error) { Errors.Enqueue(error.ToString()); _exit = 1; }
                File.WriteAllText(Path.Combine(Output, "result.json"), JsonSerializer.Serialize(new
                { Passed = _exit == 0 && Errors.IsEmpty, Checks, Errors = Errors.ToArray() }, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine($"Image prefetch: {Checks.Count} checks; errors={Errors.Count}");
                application.Shutdown(); Dispatcher.ExitAllFrames();
            }
        }));
        Dispatcher.Run(); return _exit;
    }

    private static async Task RunAsync(App app)
    {
        var root = Path.Combine(Output, "fixtures", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var files = Enumerable.Range(0, 7).Select(index => Jpeg(root, index)).ToArray();
        var stamps = files.Select(path => (Path: path, Bytes: File.ReadAllBytes(path), Modified: File.GetLastWriteTimeUtc(path))).ToArray();
        ClearCache();
        Check(!(bool)Priority.GetProperty("HasForeground", Methods)!.GetValue(null)!, "No foreground decoder scope is retained before testing.");

        using (var pending = new CancellationTokenSource())
        {
            Check((bool)Static(Priority, "TryRegisterBackground", pending)!, "Idle speculation can register a cancellation owner.");
            using var user = (IDisposable)Static(Priority, "EnterForeground")!;
            Check(pending.IsCancellationRequested, "A selected preview immediately cancels registered speculative work.");
            Check((bool)Priority.GetProperty("HasForeground", Methods)!.GetValue(null)!, "Foreground work remains registered until its scope ends.");
            using var rejected = new CancellationTokenSource();
            Check(!(bool)Static(Priority, "TryRegisterBackground", rejected)!, "Speculation cannot register behind an active foreground request.");
            user.Dispose();
            Check(!(bool)Priority.GetProperty("HasForeground", Methods)!.GetValue(null)!, "Foreground scope disposal is idempotent and restores idle admission.");
        }

        var gate = (SemaphoreSlim)typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker", true)!.GetProperty("WorkerGate", Methods)!.GetValue(null)!;
        await gate.WaitAsync();
        try
        {
            var skipped = await LoadAsync(files[6], prefetch: true).WaitAsync(TimeSpan.FromSeconds(3));
            Check(skipped is null && gate.CurrentCount == 0, "A speculative cache miss skips an occupied decoder gate instead of queuing or stealing it.");
        }
        finally { gate.Release(); }
        Check(!Has(files[6]), "Skipped speculation cannot publish an absent result to the cache.");
        var overBudget = Path.Combine(root, "zz-over-prefetch-budget.jpg");
        using (var file = File.Create(overBudget)) file.SetLength(8L * 1024 * 1024 + 1);
        // A deliberately invalid launcher makes this fail if the budget check
        // ever attempts Process.Start, even if a real decoder would return an
        // Unsupported/null result for the invalid JPEG data.
        var neverRun = Path.Combine(root, "must-not-launch.exe");
        File.WriteAllText(neverRun, "Invalid synthetic executable; must never be launched.");
        var workerBeforeGuard = Environment.GetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER");
        try
        {
            Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", neverRun);
            var largeSkipped = await LoadAsync(overBudget, prefetch: true).WaitAsync(TimeSpan.FromSeconds(3));
            Check(largeSkipped is null && gate.CurrentCount == 1 && !Has(overBudget) && new FileInfo(overBudget).Length == 8L * 1024 * 1024 + 1,
                "An uncached source above 8 MiB is skipped with a free gate before any worker launch or cache admission.");
        }
        finally { Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", workerBeforeGuard); }
        var unc = typeof(MainWindow).GetMethod("ReadPrefetchPaths", Methods)!.Invoke(null, new object[] { @"\\unavailable.invalid\photos", CancellationToken.None });
        Check(unc is null, "UNC folders are rejected before speculative filesystem access.");

        _window = new MainWindow(); app.MainWindow = _window;
        await ShowAsync(files[0], first: true);
        var firstSource = Source();
        await Task.Delay(500);
        Check(!Has(files[1]) && ReferenceEquals(Source(), firstSource), "An initial photo alone does not guess a direction or replace the displayed image.");
        await ShowAsync(files[1]);
        await WaitAsync(() => Field("_imagePrefetchCancellation") is null, "first stride observation");
        Check(!Has(files[2]), "One observed move is insufficient to start speculation.");

        await ShowAsync(files[2]);
        var current = Source(); var title = Control<TextBlock>("FileNameText").Text;
        await WaitAsync(() => Has(files[3]) && Field("_imagePrefetchCancellation") is null, "learned next photo");
        Check(ReferenceEquals(Source(), current) && Control<TextBlock>("FileNameText").Text == title && CurrentPath() == files[2],
            "Two matching observed moves prefetch the next photo without changing current pixels, title or selection.");
        Check(Has(files[1]) && Has(files[2]) && Has(files[3]) && !Has(files[0]),
            "The shared cache retains current/previous/next and evicts the older fourth result.");
        var cached = await LoadAsync(files[3]);
        await gate.WaitAsync();
        try
        {
            var repeated = await LoadAsync(files[3], prefetch: true).WaitAsync(TimeSpan.FromSeconds(3));
            Check(ReferenceEquals(Bitmap(cached!), Bitmap(repeated!)) && gate.CurrentCount == 0,
                "A prefetched image returns the identical frozen bitmap even while the decoder gate is occupied.");
        }
        finally { gate.Release(); }
        await Task.Delay(500);
        Check(!Has(files[4]) && ReferenceEquals(Source(), current), "Completed speculation never starts a chain of more decodes during idle viewing.");

        await ShowAsync(files[3]);
        var pendingForThree = (CancellationTokenSource?)Field("_imagePrefetchCancellation");
        Check(pendingForThree is not null, "A subsequent observed move schedules one cancellable idle request.");
        var canceledBySelection = pendingForThree!.Token;
        Invoke("UpdatePreviewFromExplorer", files[4]);
        Check(canceledBySelection.IsCancellationRequested, "A new selection cancels speculative work before preparing its own preview.");
        await WaitAsync(() => CurrentPath() == files[4] && Control<TextBlock>("FileNameText").Text == Path.GetFileName(files[4]) && !(bool)Field("_previewLoading")!, "latest photo");
        var pendingForFour = (CancellationTokenSource?)Field("_imagePrefetchCancellation");
        Check(pendingForFour is not null, "The latest displayed photo owns its own independent pending speculation.");
        var canceledByHide = pendingForFour!.Token;
        _window.HidePreview();
        Check(canceledByHide.IsCancellationRequested && Field("_imagePrefetchCancellation") is null, "Hide cancels and detaches the pending speculative owner.");
        await Task.Delay(550);
        Check(!Has(files[5]) && gate.CurrentCount == 1 && !(bool)Priority.GetProperty("HasForeground", Methods)!.GetValue(null)!,
            "A hidden preview leaves neither a speculative result nor an occupied decoder/foreground scope.");
        Check(Field("_prefetchLastPath") is null && Field("_prefetchPaths") is null, "Hide ends the learned folder and navigation session.");
        foreach (var stamp in stamps)
            Check(File.ReadAllBytes(stamp.Path).AsSpan().SequenceEqual(stamp.Bytes) && File.GetLastWriteTimeUtc(stamp.Path) == stamp.Modified,
                "Synthetic JPEG source bytes and modification time remain unchanged.");
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        await Task.Delay(80);
        Check(Errors.IsEmpty, "No asynchronous WPF or unobserved background task error occurred.");
    }

    private static async Task ShowAsync(string path, bool first = false)
    {
        if (first) await ((Task)Invoke("ShowPreviewAsync", path, true, false, false, false)!).WaitAsync(TimeSpan.FromSeconds(15));
        else Invoke("UpdatePreviewFromExplorer", path);
        await WaitAsync(() => CurrentPath() == path && Control<TextBlock>("FileNameText").Text == Path.GetFileName(path) &&
            Control<Grid>("ImageView").IsVisible && SourceOrNull() is not null && !(bool)Field("_previewLoading")!, "selected photo");
    }
    private static async Task<object?> LoadAsync(string path, bool prefetch = false)
    {
        var task = (Task)Static(Rust, prefetch ? "TryPrefetchImageAsync" : "TryImageAsync", "native-image", path, CancellationToken.None)!;
        await task; return task.GetType().GetProperty("Result")!.GetValue(task);
    }
    private static object? Invoke(string method, params object?[] values) => typeof(MainWindow).GetMethod(method, Methods)!.Invoke(_window, values);
    private static object? Static(Type type, string method, params object?[] values) => type.GetMethod(method, Methods)!.Invoke(null, values);
    private static object? Field(string name) => typeof(MainWindow).GetField(name, Methods)!.GetValue(_window);
    private static T Control<T>(string name) where T : FrameworkElement => (T)_window!.FindName(name);
    private static string? CurrentPath() => (string?)Field("_currentPath");
    private static BitmapSource? SourceOrNull() => Control<Image>("PreviewImage").Source as BitmapSource;
    private static BitmapSource Source() => SourceOrNull() ?? throw new InvalidOperationException("No displayed source.");
    private static BitmapSource Bitmap(object preview) => (BitmapSource)preview.GetType().GetProperty("Image")!.GetValue(preview)!;
    private static bool Has(string path) => (bool)CacheType.GetMethod("HasCandidate", Methods)!.Invoke(Cache, new object[] { path })!;
    private static void ClearCache() => CacheType.GetMethod("Clear", Methods)!.Invoke(Cache, null);
    private static async Task WaitAsync(Func<bool> ready, string phase)
    {
        var clock = Stopwatch.StartNew();
        while (!ready()) { if (clock.ElapsedMilliseconds > 15000) throw new TimeoutException(phase); await Task.Delay(10); }
    }
    private static void Check(bool success, string text)
    { if (!success) throw new InvalidOperationException("FAIL: " + text); Checks.Add(text); Console.WriteLine("PASS: " + text); }
    private static string Jpeg(string directory, int index)
    {
        const int width = 512, height = 384;
        var pixels = new byte[width * height * 3];
        for (var y = 0; y < height; y++) for (var x = 0; x < width; x++)
        {
            var offset = (y * width + x) * 3;
            pixels[offset] = (byte)(30 + index * 23); pixels[offset + 1] = (byte)(40 + x * 170 / width); pixels[offset + 2] = (byte)(50 + y * 150 / height);
        }
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb24, null, pixels, width * 3);
        var encoder = new JpegBitmapEncoder { QualityLevel = 95 }; encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var path = Path.Combine(directory, $"photo-{index:000}.jpg"); using (var file = File.Create(path)) encoder.Save(file);
        return path;
    }
}
