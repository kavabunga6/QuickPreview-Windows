using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuickPreview;

internal static class Program
{
    private const BindingFlags Methods = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Assembly Assembly = typeof(App).Assembly;
    private static readonly Type Rust = Assembly.GetType("QuickPreview.RustPreviewBackend", true)!;
    private static readonly Type Managed = Assembly.GetType("QuickPreview.NativeImagePreviewService", true)!;
    private static readonly Type Folders = Assembly.GetType("QuickPreview.FolderPreviewService", true)!;
    private static readonly Type Cache = Assembly.GetType("QuickPreview.RenderedPreviewCache", true)!;
    private static readonly List<object> Frames = new(), Services = new(), CacheSamples = new();
    private static readonly List<string> Checks = new(), Errors = new();
    private static Options _options = null!;
    private static MainWindow? _window;
    private static int _exit;
    private static object? _browseTelemetry;

    [STAThread]
    private static int Main(string[] arguments)
    {
        if (arguments.Contains("--help"))
        {
            Console.WriteLine("--folder DIRECTORY [--backend rust|off] [--worker EXE] [--count 16] [--service-count 4] [--explorer] [--out DIRECTORY]");
            return 0;
        }
        try { _options = Options.Parse(arguments); }
        catch (Exception error) { Console.Error.WriteLine(error.Message); return 2; }
        Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", _options.Backend == "off" ? "off" : _options.Worker);
        Directory.CreateDirectory(_options.Output);
        var application = new App(); application.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", Methods)!;
        application.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), application, startup);
        application.DispatcherUnhandledException += (_, error) => { Errors.Add(error.Exception.ToString()); error.Handled = true; _exit = 1; };
        application.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await RunAsync(application); }
            catch (Exception error) { Console.Error.WriteLine(error); Errors.Add(error.ToString()); _exit = 1; }
            finally
            {
                try
                {
                    _window?.HidePreview();
                    if (_window is not null)
                        typeof(MainWindow).GetMethod("StopOriginLifetimeMonitoring", Methods)!.Invoke(_window, null);
                }
                catch (Exception error) { Errors.Add(error.ToString()); _exit = 1; }
                var report = new
                {
                    Passed = _exit == 0 && Errors.Count == 0, TimestampUtc = DateTime.UtcNow, _options.Backend, _options.Explorer,
                    WorkerSha256 = _options.Backend == "rust" ? Hash(_options.Worker) : null,
                    AssemblySha256 = Hash(Assembly.Location),
                    Scope = _options.Explorer ?
                        "Read-only photo folder in exclusively owned new Explorer HWND. No file copies/screenshots/names/pixels in report. COM SelectItem drives native WinEvents and production App timers/poll; no direct preview Update calls or keyboard injection. Measures selection request to WPF frame with Explorer foreground." :
                        "Read-only top-level image folder. No copies, screenshots, file names or original pixel values in report. Production update method; native Explorer key/selection latency is excluded.",
                    Timing = "First WPF composition callback with visible requested image, matching header and new bitmap identity; request starts before production navigation/update. ImageAssignedMs separately records source assignment. This is a composition proxy, not a physical display measurement.",
                    SelectionDrive = "Explorer mode uses COM SelectItem on the exclusively owned Explorer plus the production passive-arrow wake callback when present. Actual native WinEvents are separately counted. No SendInput/global hook injection; physical keyboard/hook dispatch latency is excluded.",
                    CachePolicy = "UI retains the production three-entry cache; independent service measurements clear it before every decode. Source hashes are read before tests, so no cold OS-cache claim.",
                    _options.DwellMs, BrowseTelemetry = _browseTelemetry, Checks, Frames, Services, CacheSamples, Errors
                };
                File.WriteAllText(Path.Combine(_options.Output, "result.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine($"RESULT: {_options.Backend}; frames={Frames.Count}; services={Services.Count}; checks={Checks.Count}; errors={Errors.Count}");
                application.Shutdown(); Dispatcher.ExitAllFrames();
            }
        }));
        Dispatcher.Run(); return _exit;
    }

    private static async Task RunAsync(App application)
    {
        var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".ico" };
        var paths = Directory.EnumerateFiles(_options.Folder).Where(path => extensions.Contains(Path.GetExtension(path)))
            .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase).Take(_options.Count).ToArray();
        if (paths.Length < 2) throw new InvalidOperationException("At least two supported image files are required.");
        if (_options.Backend == "rust" && !(bool)Rust.GetProperty("IsAvailable", Methods)!.GetValue(null)!)
            throw new InvalidOperationException("Rust backend executable is unavailable.");
        // All reads stay outside the measured sections. No source is written or copied.
        var stamps = paths.Select(path => new SourceStamp(path, new FileInfo(path).Length, File.GetLastWriteTimeUtc(path), Hash(path))).ToArray();
        ClearCache();
        var constructor = Stopwatch.StartNew(); _window = new MainWindow(); application.MainWindow = _window; constructor.Stop();
        Console.WriteLine($"WindowConstructorMs={constructor.Elapsed.TotalMilliseconds:F3}; files={paths.Length}; backend={_options.Backend}");
        using (var explorer = _options.Explorer ? await PhotoExplorerSession.OpenAsync(application, _window, _options.Folder) : null)
        {
            if (explorer is not null) Check(explorer.OwnsNewWindow, "Only a newly created Explorer HWND is owned; pre-existing windows were ignored before folder matching.");
            using var telemetry = new BrowseTelemetry(_options.Worker, explorer?.Handle ?? IntPtr.Zero);
            for (var index = 0; index < paths.Length; index++)
                await FrameAsync(paths[index], index, index == 0 ? "first-opening" : "neighbor-update", index == 0, explorer);
            // Back/forth on the same pair tests actual image cache through the window.
            await FrameAsync(paths[^2], paths.Length - 2, "cached-back", false, explorer);
            await FrameAsync(paths[^1], paths.Length - 1, "cached-forward", false, explorer);
            _window.HidePreview();
            await Task.Delay(100);
            _browseTelemetry = await telemetry.FinishAsync();
        }
        for (var index = 0; index < Math.Min(paths.Length, _options.ServiceCount); index++)
        {
            var path = paths[index];
            var metadataClock = Stopwatch.StartNew();
            _ = await CallAsync(Folders, "ReadPathInfoAsync", path, CancellationToken.None);
            metadataClock.Stop();
            ClearCache();
            var before = GC.CollectionCount(2); var clock = Stopwatch.StartNew();
            var preview = await LoadAsync(path); clock.Stop(); var bitmap = Bitmap(preview);
            ValidateBitmap(bitmap);
            Services.Add(new { Sample = index, Bytes = stamps[index].Bytes, bitmap.PixelWidth, bitmap.PixelHeight,
                MetadataMs = metadataClock.Elapsed.TotalMilliseconds, DecodeAndTransportMs = clock.Elapsed.TotalMilliseconds,
                Gen2Collections = GC.CollectionCount(2) - before });
            Console.WriteLine($"SERVICE #{index}: {bitmap.PixelWidth}x{bitmap.PixelHeight}; {clock.Elapsed.TotalMilliseconds:F2}ms; metadata={metadataClock.Elapsed.TotalMilliseconds:F2}ms");
        }
        ClearCache();
        var a = await LoadAsync(paths[0]); var b = await LoadAsync(paths[1]);
        var gate = (SemaphoreSlim)Assembly.GetType("QuickPreview.IsolatedPreviewWorker", true)!.GetProperty("WorkerGate", Methods)!.GetValue(null)!;
        await gate.WaitAsync();
        try
        {
            for (var repeat = 0; repeat < 5; repeat++)
            {
                using var token = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var clock = Stopwatch.StartNew(); var same = await LoadAsync(paths[0], token.Token); clock.Stop();
                Check(ReferenceEquals(Bitmap(a), Bitmap(same)), "A→B→A reuses frozen pixels without a decoder while the worker gate is occupied.");
                CacheSamples.Add(new { Repeat = repeat, ServiceMs = clock.Elapsed.TotalMilliseconds });
            }
        }
        finally { gate.Release(); }
        foreach (var stamp in stamps)
            Check(new FileInfo(stamp.Path).Length == stamp.Bytes && File.GetLastWriteTimeUtc(stamp.Path) == stamp.Modified && Hash(stamp.Path) == stamp.Hash,
                "Selected source bytes and modification time remain unchanged.");
        Check(Errors.Count == 0, "No asynchronous WPF errors.");
    }

    private static async Task FrameAsync(string path, int index, string phase, bool first, PhotoExplorerSession? explorer = null)
    {
        var image = Control<Image>("PreviewImage");
        using var probe = new FrameProbe(_window!, path, image.Source);
        var gc0 = GC.CollectionCount(0); var gc2 = GC.CollectionCount(2); var allocated = GC.GetTotalAllocatedBytes(false);
        using var host = Process.GetCurrentProcess(); var cpu = host.TotalProcessorTime;
        probe.Start();
        if (explorer is not null)
        {
            explorer.Select(path);
            if (first) explorer.TogglePreview();
        }
        else if (first)
        {
            var task = (Task)typeof(MainWindow).GetMethod("ShowPreviewAsync", Methods)!.Invoke(_window, new object[] { path, true, false, false, false })!;
            await task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        else typeof(MainWindow).GetMethod("UpdatePreviewFromExplorer", Methods)!.Invoke(_window, new object[] { path });
        var invokeCompletedMs = probe.ElapsedMs;
        var visible = await probe.Ready.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var bitmap = (BitmapSource)image.Source; ValidateBitmap(bitmap);
        Check((string?)typeof(MainWindow).GetField("_currentPath", Methods)!.GetValue(_window) == path, "Visible frame matches the latest requested path.");
        if (explorer is not null)
        {
            explorer.AssertPreviewState();
            Check(true, "Production origin matches the owned Explorer; Explorer retains foreground and preview remains above it without persistent topmost.");
        }
        var nativeEvents = explorer?.EventsAfter(probe.StartedTimestamp);
        Frames.Add(new { Sample = index, Phase = phase, Bytes = new FileInfo(path).Length, bitmap.PixelWidth, bitmap.PixelHeight,
            InvokeCompletedMs = invokeCompletedMs, NativeWinEvents = nativeEvents?.Count, FirstNativeEventMs = nativeEvents?.FirstMs,
            VisibleFrameMs = visible, probe.ImageAssignedMs, probe.FirstHeaderFrameMs, probe.MaximumDispatcherGapMs,
            HostCpuMs = (host.TotalProcessorTime - cpu).TotalMilliseconds, AllocatedMiB = (GC.GetTotalAllocatedBytes(false) - allocated) / 1048576d,
            Gen0Collections = GC.CollectionCount(0) - gc0, Gen2Collections = GC.CollectionCount(2) - gc2 });
        Console.WriteLine($"FRAME #{index} {phase}: {bitmap.PixelWidth}x{bitmap.PixelHeight}; visible={visible:F2}ms; assigned={probe.ImageAssignedMs:F2}ms; dispatcherGap={probe.MaximumDispatcherGapMs:F2}ms");
        await Task.Delay(_options.DwellMs);
    }

    private static void ValidateBitmap(BitmapSource bitmap)
    {
        if (!bitmap.IsFrozen || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0 || (long)bitmap.PixelWidth * bitmap.PixelHeight > 16_000_000)
            throw new InvalidDataException("Invalid or mutable output bitmap.");
        var stride = (bitmap.Format.BitsPerPixel + 7) / 8;
        var pixel = new byte[stride];
        // Force a real pixel read without recording private photo pixels.
        bitmap.CopyPixels(new Int32Rect(bitmap.PixelWidth / 2, bitmap.PixelHeight / 2, 1, 1), pixel, stride, 0);
    }
    private static async Task<object> LoadAsync(string path, CancellationToken token = default) =>
        (await (_options.Backend == "rust" ? CallAsync(Rust, "TryImageAsync", "native-image", path, token) :
            CallAsync(Managed, "LoadAsync", path, token))) ?? throw new InvalidDataException("Backend returned Unsupported for a selected ordinary raster.");
    private static BitmapSource Bitmap(object preview) => (BitmapSource)preview.GetType().GetProperty("Image")!.GetValue(preview)!;
    private static async Task<object?> CallAsync(Type type, string method, params object[] arguments)
    {
        Task task;
        try { task = (Task)type.GetMethod(method, Methods)!.Invoke(null, arguments)!; }
        catch (TargetInvocationException error) when (error.InnerException is not null) { throw error.InnerException; }
        await task; return task.GetType().GetProperty("Result")?.GetValue(task);
    }
    private static void ClearCache() => Cache.GetMethod("Clear", Methods)!.Invoke(Cache.GetField("Shared", Methods)!.GetValue(null), null);
    private static T Control<T>(string name) where T : FrameworkElement => (T)_window!.FindName(name);
    private static string Hash(string path) { using var file = File.OpenRead(path); using var hash = SHA256.Create(); return Convert.ToHexString(hash.ComputeHash(file)); }
    private static void Check(bool success, string text) { if (!success) throw new InvalidDataException(text); Checks.Add(text); }
    private sealed record SourceStamp(string Path, long Bytes, DateTime Modified, string Hash);

    private sealed class FrameProbe : IDisposable
    {
        private readonly MainWindow _window;
        private readonly string _name;
        private readonly ImageSource? _previous;
        private readonly Image _image;
        private readonly DependencyPropertyDescriptor _descriptor;
        private readonly DispatcherTimer _heartbeat;
        private readonly Stopwatch _clock = new();
        private double _lastTick;
        internal long StartedTimestamp { get; private set; }
        internal double ElapsedMs => _clock.Elapsed.TotalMilliseconds;
        internal TaskCompletionSource<double> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal double? ImageAssignedMs { get; private set; }
        internal double? FirstHeaderFrameMs { get; private set; }
        internal double MaximumDispatcherGapMs { get; private set; }
        internal FrameProbe(MainWindow window, string path, ImageSource? previous)
        {
            _window = window; _name = Path.GetFileName(path); _previous = previous;
            _image = (Image)window.FindName("PreviewImage");
            _descriptor = DependencyPropertyDescriptor.FromProperty(Image.SourceProperty, typeof(Image));
            _descriptor.AddValueChanged(_image, SourceChanged);
            _heartbeat = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(20) };
            _heartbeat.Tick += Heartbeat;
        }
        internal void Start() { StartedTimestamp = Stopwatch.GetTimestamp(); _clock.Start(); _heartbeat.Start(); }
        private void Heartbeat(object? sender, EventArgs args)
        {
            var now = _clock.Elapsed.TotalMilliseconds;
            MaximumDispatcherGapMs = Math.Max(MaximumDispatcherGapMs, now - _lastTick); _lastTick = now;
        }
        private void SourceChanged(object? sender, EventArgs args)
        {
            if (!_clock.IsRunning || _image.Source is null || ReferenceEquals(_image.Source, _previous)) return;
            ImageAssignedMs ??= _clock.Elapsed.TotalMilliseconds;
            // A permanent Rendering subscription forces continuous WPF frames
            // while decoding. Arm the probe only when a new bitmap is assigned.
            CompositionTarget.Rendering -= Render;
            CompositionTarget.Rendering += Render;
        }
        private void Render(object? sender, EventArgs args)
        {
            if (!_clock.IsRunning || !_window.IsVisible || _window.Opacity <= .01 || !IsWindowVisible(new WindowInteropHelper(_window).Handle)) return;
            if (((TextBlock)_window.FindName("FileNameText")).Text != _name) return;
            FirstHeaderFrameMs ??= _clock.Elapsed.TotalMilliseconds;
            if (((FrameworkElement)_window.FindName("ErrorView")).IsVisible)
            { Ready.TrySetException(new InvalidDataException("The selected photo showed ErrorView.")); return; }
            if (!((FrameworkElement)_window.FindName("ImageView")).IsVisible || _image.Source is null || ReferenceEquals(_image.Source, _previous)) return;
            CompositionTarget.Rendering -= Render;
            Ready.TrySetResult(_clock.Elapsed.TotalMilliseconds);
        }
        public void Dispose() { _heartbeat.Stop(); _heartbeat.Tick -= Heartbeat; CompositionTarget.Rendering -= Render; _descriptor.RemoveValueChanged(_image, SourceChanged); }
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
    }

    private sealed record Options(string Folder, string Backend, string Worker, int Count, int ServiceCount, string Output, bool Explorer, int DwellMs)
    {
        internal static Options Parse(string[] args)
        {
            string? folder = null, worker = null, output = null; var backend = "rust"; var count = 16; var serviceCount = 4; var explorer = false; var dwellMs = 30;
            for (var index = 0; index < args.Length; index++)
            {
                if (args[index] == "--explorer") { explorer = true; continue; }
                if (index + 1 >= args.Length) throw new ArgumentException("Missing option value.");
                var value = args[++index];
                switch (args[index - 1])
                {
                    case "--folder": folder = Path.GetFullPath(value); break;
                    case "--backend": backend = value; break;
                    case "--worker": worker = Path.GetFullPath(value); break;
                    case "--out": output = Path.GetFullPath(value); break;
                    case "--count": count = Math.Clamp(int.Parse(value), 2, 256); break;
                    case "--service-count": serviceCount = Math.Clamp(int.Parse(value), 0, 256); break;
                    case "--dwell-ms": dwellMs = Math.Clamp(int.Parse(value), 0, 2000); break;
                    default: throw new ArgumentException("Unknown option.");
                }
            }
            if (folder is null || !Directory.Exists(folder)) throw new ArgumentException("--folder must name an existing image directory.");
            if (backend is not ("rust" or "off")) throw new ArgumentException("--backend must be rust or off.");
            worker ??= Path.Combine(AppContext.BaseDirectory, "QuickPreview.ImageWorker.exe");
            output ??= Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../..", "artifacts", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + backend));
            return new(folder, backend, worker, count, serviceCount, output, explorer, dwellMs);
        }
    }
}
