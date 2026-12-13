using System.Diagnostics;
using System.IO;
using System.Reflection;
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
    private static readonly string Output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../artifacts"));
    private static readonly Type Backend = typeof(App).Assembly.GetType("QuickPreview.RustPreviewBackend", true)!;
    private static readonly Type Cache = typeof(App).Assembly.GetType("QuickPreview.RenderedPreviewCache", true)!;
    private static readonly List<string> Checks = new(), Errors = new();
    private static MainWindow? _window;
    private static string _baseline = string.Empty, _candidate = string.Empty;
    private static int _exit;

    [STAThread]
    private static int Main(string[] arguments)
    {
        var pixelsOnly = arguments.Length == 3 && arguments[2] == "--pixels-only";
        if ((arguments.Length != 2 && !pixelsOnly) || arguments[0] != "--baseline-worker")
        { Console.Error.WriteLine("Usage: --baseline-worker <baseline-exe> [--pixels-only]"); return 2; }
        _baseline = Path.GetFullPath(arguments[1]);
        _candidate = Environment.GetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER") ?? Path.Combine(AppContext.BaseDirectory, "QuickPreview.ImageWorker.exe");
        if (!File.Exists(_baseline) || !File.Exists(_candidate) || string.Equals(_baseline, _candidate, StringComparison.OrdinalIgnoreCase))
        { Console.Error.WriteLine("Two existing, separate baseline/candidate worker paths are required."); return 2; }
        Directory.CreateDirectory(Output);
        if (pixelsOnly)
        {
            // Generate fixtures on this STA, without starting App, the dispatcher
            // loop, any windows or the Explorer integration.
            try { RunAsync(null).GetAwaiter().GetResult(); }
            catch (Exception error) { Errors.Add(error.ToString()); Console.Error.WriteLine(error); _exit = 1; }
            finally
            {
                Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", _candidate);
                WriteResult(pixelsOnly: true);
            }
            return _exit;
        }
        var application = new App(); application.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", Methods)!;
        application.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), application, startup);
        application.DispatcherUnhandledException += (_, error) => { Errors.Add(error.Exception.ToString()); error.Handled = true; _exit = 1; };
        application.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await RunAsync(application); }
            catch (Exception error) { Errors.Add(error.ToString()); Console.Error.WriteLine(error); _exit = 1; }
            finally
            {
                Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", _candidate);
                _window?.HidePreview();
                if (_window is not null) typeof(MainWindow).GetMethod("StopOriginLifetimeMonitoring", Methods)!.Invoke(_window, null);
                WriteResult(pixelsOnly: false);
                application.Shutdown(); Dispatcher.ExitAllFrames();
            }
        }));
        Dispatcher.Run(); return _exit;
    }

    private static void WriteResult(bool pixelsOnly)
    {
        File.WriteAllText(Path.Combine(Output, "result.json"), JsonSerializer.Serialize(new
        {
            Passed = _exit == 0 && Errors.Count == 0, PixelsOnly = pixelsOnly,
            WorkerSha256 = Hash(_candidate), BaselineSha256 = Hash(_baseline), Checks, Errors
        }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Image quality: {Checks.Count} checks; errors={Errors.Count}");
    }

    private static async Task RunAsync(App? application)
    {
        var root = Path.Combine(Output, "fixtures", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var jpeg = CreateJpeg(root);
        var paths = Enumerable.Range(1, 8).Select(orientation => WithOrientation(root, jpeg, orientation)).ToArray();
        var png = CreatePng(root);
        var sources = paths.Append(jpeg).Append(png).Select(path => new
        { Path = path, Bytes = new FileInfo(path).Length, Modified = File.GetLastWriteTimeUtc(path), Sha = Hash(path) }).ToArray();
        BitmapSource? first = null;
        for (var index = 0; index < paths.Length; index++)
        {
            var before = await LoadAsync(paths[index], _baseline);
            var expectedHash = PixelsHash(before);
            var after = await LoadAsync(paths[index], _candidate);
            var width = index >= 4 ? 3000 : 4000; var height = index >= 4 ? 4000 : 3000;
            Check(after.IsFrozen && after.PixelWidth == width && after.PixelHeight == height,
                $"EXIF {index + 1}: full 12-MP dimensions are retained in the oriented image.");
            Check(PixelsHash(after) == expectedHash, $"EXIF {index + 1}: every original pixel matches the baseline.");
            if (application is null)
            {
                Check(after is InteropBitmap, $"EXIF {index + 1}: WIC delivered a shared-memory bitmap.");
                VerifyAfterCollection(after, expectedHash, $"EXIF {index + 1}");
            }
            AssertCorners(after, index + 1);
            if (index == 0 && application is not null) first = after;
        }
        var beforePng = await LoadAsync(png, _baseline); var afterPng = await LoadAsync(png, _candidate);
        var expectedPngHash = PixelsHash(beforePng);
        Check(afterPng.IsFrozen && afterPng.PixelWidth == 320 && afterPng.PixelHeight == 240 &&
            expectedPngHash == PixelsHash(afterPng), "All PNG alpha/premultiplied pixels match the baseline exactly.");
        if (application is null)
        {
            Check(afterPng is InteropBitmap, "PNG pixels are shared without a temporary file.");
            VerifyAfterCollection(afterPng, expectedPngHash, "PNG");
        }
        var alpha = new byte[4]; afterPng.CopyPixels(new Int32Rect(100, 100, 1, 1), alpha, 4, 0);
        Check(alpha[3] == 128, "The transparent PNG retains its original alpha.");
        ClearCache(); Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", _candidate);
        if (application is not null) await VerifyWindowAsync(application, paths, first!);
        foreach (var source in sources)
            Check(new FileInfo(source.Path).Length == source.Bytes && File.GetLastWriteTimeUtc(source.Path) == source.Modified && Hash(source.Path) == source.Sha,
                "Generated source bytes and timestamps remain unchanged.");
        if (application is not null) Check(Errors.Count == 0, "No asynchronous WPF errors occurred.");
    }

    private static void VerifyAfterCollection(BitmapSource image, string expectedHash, string label)
    {
        // The worker has exited. Release cache ownership and finalize any
        // unreachable transport objects before reading every pixel again.
        ClearCache();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check(PixelsHash(image) == expectedHash, $"{label}: all pixels survive cache eviction and finalization.");
        GC.KeepAlive(image);
    }

    private static async Task VerifyWindowAsync(App application, string[] paths, BitmapSource first)
    {
        _window = new MainWindow(); application.MainWindow = _window;
        await ShowAsync(paths[0]);
        var displayed = Source();
        Check(displayed.PixelWidth == 4000 && displayed.PixelHeight == 3000 && PixelsHash(displayed) == PixelsHash(first),
            "The real window's first frame retains the exact full-resolution JPEG pixels.");
        var handle = new WindowInteropHelper(_window).Handle;
        var rectangle = new Rect(_window.Left, _window.Top, _window.Width, _window.Height);
        Invoke("SetImageZoom", 1d, null!);
        Check(ReferenceEquals(Source(), displayed) && Math.Abs((double)Field("_imageZoom")! - 1) < .0001,
            "100% zoom is immediate and uses the same original full-resolution bitmap.");
        await SettleAsync();
        var scroll = Control<ScrollViewer>("ImageScrollViewer"); scroll.ScrollToHorizontalOffset(180); scroll.ScrollToVerticalOffset(220); await SettleAsync();
        Check(scroll.HorizontalOffset > 0 && scroll.VerticalOffset > 0, "Original resolution retains real scroll and pan detail.");
        Check(handle == new WindowInteropHelper(_window).Handle && rectangle.Equals(new Rect(_window.Left, _window.Top, _window.Width, _window.Height)),
            "Zoom retains the native preview window and its rectangle.");
        Invoke("FitImageToViewport"); await SettleAsync(); Capture("original-pixels-fit.png");
        var gate = (SemaphoreSlim)typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker", true)!.GetProperty("WorkerGate", Methods)!.GetValue(null)!;
        await gate.WaitAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var cached = await LoadCurrentAsync(paths[0], timeout.Token);
            Check(ReferenceEquals(displayed, cached), "The optimized image cache returns full frozen pixels without the occupied decoder gate.");
        }
        finally { gate.Release(); }
        ClearCache();
        Invoke("UpdatePreviewFromExplorer", paths[1]); await Task.Delay(20);
        Invoke("UpdatePreviewFromExplorer", paths[5]); await Task.Delay(20);
        Invoke("UpdatePreviewFromExplorer", paths[7]);
        await WaitAsync(() => Control<TextBlock>("FileNameText").Text == Path.GetFileName(paths[7]) &&
            Control<Grid>("ImageView").IsVisible && Source().PixelWidth == 3000 && Source().PixelHeight == 4000, "final rapid image");
        await SettleAsync();
        Check(_window!.Preview.RequestedPath == paths[7] && (bool)Field("_imageFitMode")! &&
            handle == new WindowInteropHelper(_window).Handle,
            "Rapid arrows retain the final oriented full image in the same fitted native window.");
    }

    private static void AssertCorners(BitmapSource image, int orientation)
    {
        var originals = new[] { new byte[] { 20, 20, 220 }, new byte[] { 30, 200, 20 }, new byte[] { 220, 30, 20 }, new byte[] { 20, 210, 220 } };
        var mapping = orientation switch
        {
            2 => new[] { 1, 0, 3, 2 }, 3 => new[] { 3, 2, 1, 0 }, 4 => new[] { 2, 3, 0, 1 },
            5 => new[] { 0, 2, 1, 3 }, 6 => new[] { 2, 0, 3, 1 }, 7 => new[] { 3, 1, 2, 0 },
            8 => new[] { 1, 3, 0, 2 }, _ => new[] { 0, 1, 2, 3 }
        };
        for (var corner = 0; corner < 4; corner++)
        {
            var x = corner % 2 == 0 ? image.PixelWidth / 10 : image.PixelWidth * 9 / 10;
            var y = corner / 2 == 0 ? image.PixelHeight / 10 : image.PixelHeight * 9 / 10;
            var pixel = new byte[4]; image.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
            Check(Enumerable.Range(0, 3).All(channel => Math.Abs(pixel[channel] - originals[mapping[corner]][channel]) <= 12) && pixel[3] == 255,
                $"EXIF {orientation}: expected corner{corner + 1} color and opacity are preserved.");
        }
    }
    private static async Task<BitmapSource> LoadAsync(string path, string worker)
    { Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", worker); ClearCache(); return await LoadCurrentAsync(path, CancellationToken.None); }
    private static async Task<BitmapSource> LoadCurrentAsync(string path, CancellationToken token)
    {
        var task = (Task)Backend.GetMethod("TryImageAsync", Methods)!.Invoke(null, new object[] { "native-image", path, token })!;
        await task;
        var preview = task.GetType().GetProperty("Result")!.GetValue(task) ?? throw new InvalidDataException("Image was unexpectedly unsupported.");
        return (BitmapSource)preview.GetType().GetProperty("Image")!.GetValue(preview)!;
    }
    private static async Task ShowAsync(string path)
    {
        await ((Task)Invoke("ShowPreviewAsync", path, true, false, false, false)!).WaitAsync(TimeSpan.FromSeconds(20));
        await WaitAsync(() => _window!.IsVisible && Control<Grid>("ImageView").IsVisible && Control<TextBlock>("FileNameText").Text == Path.GetFileName(path), "image shown");
        await SettleAsync();
    }
    private static object? Invoke(string method, params object[] arguments) => typeof(MainWindow).GetMethod(method, Methods)!.Invoke(_window, arguments);
    private static object? Field(string name) => typeof(MainWindow).GetField(name, Methods)!.GetValue(_window);
    private static T Control<T>(string name) where T : FrameworkElement => (T)_window!.FindName(name);
    private static BitmapSource Source() => (BitmapSource)Control<Image>("PreviewImage").Source;
    private static void ClearCache() => Cache.GetMethod("Clear", Methods)!.Invoke(Cache.GetField("Shared", Methods)!.GetValue(null), null);
    private static async Task SettleAsync() { _window!.UpdateLayout(); await _window.Dispatcher.InvokeAsync(() => _window.UpdateLayout(), DispatcherPriority.ApplicationIdle); await Task.Delay(30); }
    private static async Task WaitAsync(Func<bool> ready, string phase)
    { var timer = Stopwatch.StartNew(); while (!ready()) { if (timer.ElapsedMilliseconds > 20000) throw new TimeoutException(phase); await Task.Delay(10); } }
    private static void Check(bool success, string text)
    { if (!success) throw new InvalidDataException(text); Checks.Add(text); Console.WriteLine("PASS: " + text); }
    private static string Hash(string path) { using var file = File.OpenRead(path); using var hash = SHA256.Create(); return Convert.ToHexString(hash.ComputeHash(file)); }
    private static string PixelsHash(BitmapSource bitmap)
    {
        var bytes = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4]; bitmap.CopyPixels(bytes, bitmap.PixelWidth * 4, 0);
        using var hash = SHA256.Create(); return Convert.ToHexString(hash.ComputeHash(bytes));
    }
    private static string CreateJpeg(string root)
    {
        const int width = 4000, height = 3000;
        var visual = new DrawingVisual(); using (var drawing = visual.RenderOpen())
        {
            var colors = new[] { Color.FromRgb(220,20,20), Color.FromRgb(20,200,30), Color.FromRgb(20,30,220), Color.FromRgb(220,210,20) };
            for (var corner = 0; corner < 4; corner++) drawing.DrawRectangle(new SolidColorBrush(colors[corner]), null,
                new Rect(corner % 2 * width / 2d, corner / 2 * height / 2d, width / 2d, height / 2d));
            for (var y = height / 3; y < height * 2 / 3; y += 11)
                drawing.DrawLine(new Pen(Brushes.Black, y % 3 + 1), new Point(width / 8d, y), new Point(width * 7 / 8d, y));
            drawing.DrawRectangle(Brushes.White, null, new Rect(width / 7d, height * .38, width * .7, height * .2));
            var text = new FormattedText("Aa Bb 0123456789 100% CAD\nFine detail — original pixels", System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 88, Brushes.Black, 1);
            drawing.DrawText(text, new Point(width / 6d, height * .4));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
        var path = Path.Combine(root, "original-detail.jpg"); var encoder = new JpegBitmapEncoder { QualityLevel = 95 }; encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path); encoder.Save(output); return path;
    }
    private static string WithOrientation(string root, string original, int orientation)
    {
        var jpeg = File.ReadAllBytes(original);
        var payload = new byte[] { 69,120,105,102,0,0,73,73,42,0,8,0,0,0,1,0,18,1,3,0,1,0,0,0,(byte)orientation,0,0,0,0,0,0,0 };
        var path = Path.Combine(root, "orientation-" + orientation + ".jpg");
        using var output = File.Create(path); output.Write(jpeg.AsSpan(0, 2)); output.Write(new byte[] { 255,225,0,(byte)(payload.Length+2) }); output.Write(payload); output.Write(jpeg.AsSpan(2)); return path;
    }
    private static string CreatePng(string root)
    {
        var bytes = new byte[320 * 240 * 4]; for (var index = 0; index < bytes.Length; index += 4)
        { bytes[index] = 77; bytes[index + 1] = 22; bytes[index + 2] = 128; bytes[index + 3] = 128; }
        var bitmap = BitmapSource.Create(320, 240, 96, 96, PixelFormats.Pbgra32, null, bytes, 320 * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); var path = Path.Combine(root, "alpha.png");
        using var output = File.Create(path); encoder.Save(output); return path;
    }
    private static void Capture(string name)
    {
        var content = (FrameworkElement)_window!.Content; var bitmap = new RenderTargetBitmap((int)content.ActualWidth, (int)content.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(Path.Combine(Output, name)); encoder.Save(output);
    }
}
