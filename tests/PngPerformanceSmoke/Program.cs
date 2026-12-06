using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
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
    private static readonly Type NativeImages = typeof(App).Assembly.GetType("QuickPreview.NativeImagePreviewService", true)!;
    private static readonly Type Folders = typeof(App).Assembly.GetType("QuickPreview.FolderPreviewService", true)!;
    private static readonly List<object> Measurements = new();
    private static readonly List<Exception> Errors = new();
    private static int _exit, _checks;
    private static string _label = "baseline";
    private static int _iterations = 5;

    [STAThread]
    private static int Main(string[] args)
    {
        _label = args.FirstOrDefault(value => !value.StartsWith("--", StringComparison.Ordinal)) ?? "baseline";
        var iterationIndex = Array.IndexOf(args, "--iterations");
        if (iterationIndex >= 0 && iterationIndex + 1 < args.Length)
            _iterations = Math.Clamp(int.Parse(args[iterationIndex + 1], CultureInfo.InvariantCulture), 2, 15);
        var app = new App();
        app.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        app.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), app, startup);
        app.DispatcherUnhandledException += (_, e) => { Errors.Add(e.Exception); Console.Error.WriteLine(e.Exception); e.Handled = true; _exit = 1; };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            var reportDirectory = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../..", "artifacts"));
            Directory.CreateDirectory(reportDirectory);
            try { await RunAsync(app, reportDirectory); }
            catch (Exception error) { Console.Error.WriteLine(error); Errors.Add(error); _exit = 1; }
            finally
            {
                var report = new
                {
                    Label = _label,
                    TimestampUtc = DateTime.UtcNow,
                    Units = "milliseconds; first request and median of subsequent requests in this harness, not a cold OS-cache measurement",
                    AssemblySha256 = Hash(typeof(App).Assembly.Location),
                    Iterations = _iterations, Checks = _checks,
                    Measurements, Errors = Errors.Select(error => error.ToString()).ToArray()
                };
                var reportPath = Path.Combine(reportDirectory, _label + ".json");
                File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine("REPORT=" + reportPath);
                app.Shutdown(); Dispatcher.ExitAllFrames();
            }
        }));
        Dispatcher.Run();
        return _exit;
    }

    private static async Task RunAsync(App app, string reportDirectory)
    {
        var root = Path.Combine(reportDirectory, "fixtures");
        Directory.CreateDirectory(root);
        var fixtures = new[]
        {
            WriteScreenshot(Path.Combine(root, "Screenshot-like-302x380.png"), 302, 380),
            WriteScreenshot(Path.Combine(root, "Screenshot-like-1920x1080.png"), 1920, 1080)
        };
        foreach (var fixture in fixtures)
        {
            var before = Hash(fixture.Path);
            var constructor = Stopwatch.StartNew();
            var preview = new MainWindow(); app.MainWindow = preview;
            constructor.Stop();
            try
            {
                var visible = new List<double>();
                for (var index = 0; index < _iterations; index++)
                {
                    using var frame = new FirstFrame(preview, Path.GetFileName(fixture.Path));
                    var timer = Stopwatch.StartNew();
                    frame.Start(timer);
                    var task = (Task)typeof(MainWindow).GetMethod("ShowPreviewAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(preview, new object[] { fixture.Path, true, false, false, false })!;
                    await task.WaitAsync(TimeSpan.FromSeconds(15));
                    await frame.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    visible.Add(frame.Ready.Task.Result);
                    var image = ((Image)preview.FindName("PreviewImage")).Source as BitmapSource;
                    Check(image is not null && image.PixelWidth == fixture.Width && image.PixelHeight == fixture.Height,
                        fixture.Name + ": first visible frame uses the original image resolution", quiet: index > 0);
                    preview.HidePreview();
                    await Task.Delay(25);
                }

                var metadata = await SampleAsync(async () =>
                {
                    var result = await CallAsync(Folders, "ReadPathInfoAsync", fixture.Path, CancellationToken.None);
                    if (result is null || !(bool)result.GetType().GetProperty("Exists")!.GetValue(result)!)
                        throw new InvalidOperationException("Metadata did not resolve own PNG fixture");
                });
                var decoding = await SampleAsync(async () =>
                {
                    var result = await CallAsync(NativeImages, "LoadAsync", fixture.Path, CancellationToken.None);
                    var bitmap = (BitmapSource)result!.GetType().GetProperty("Image")!.GetValue(result)!;
                    if (!bitmap.IsFrozen || bitmap.PixelWidth != fixture.Width || bitmap.PixelHeight != fixture.Height)
                        throw new InvalidOperationException("Native PNG decode changed dimensions or returned an unfrozen bitmap");
                });
                Check(Hash(fixture.Path) == before, fixture.Name + ": source bytes remain unchanged");
                var measurement = new
                {
                    Fixture = fixture.Name, fixture.Width, fixture.Height, Bytes = new FileInfo(fixture.Path).Length,
                    WindowConstructorMs = constructor.Elapsed.TotalMilliseconds,
                    Metadata = Summarize(metadata), Decode = Summarize(decoding), FirstVisibleFrame = Summarize(visible)
                };
                Measurements.Add(measurement);
                Console.WriteLine(JsonSerializer.Serialize(measurement));
            }
            finally
            {
                preview.HidePreview();
                typeof(MainWindow).GetMethod("StopOriginLifetimeMonitoring", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(preview, null);
            }
        }

        // Keep startup measurements in the same order as the original baseline:
        // the barrier regression must not prewarm a decoder before first-open.
        await CheckContainedWorkerBarrierAsync(fixtures[0].Path, root);
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            await ExpectAsync<OperationCanceledException>(() => CallAsync(NativeImages, "LoadAsync", fixtures[0].Path, cancellation.Token),
                "Already-cancelled PNG request is rejected");
        }
        var huge = Path.Combine(root, "Oversize-header-400MP.png");
        _ = WriteScreenshot(huge, 1, 1);
        var bytes = File.ReadAllBytes(huge);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), 20_000);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), 20_000);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(29), Crc(bytes.AsSpan(12, 17)));
        File.WriteAllBytes(huge, bytes);
        try
        {
            await CallAsync(NativeImages, "LoadAsync", huge, CancellationToken.None);
            throw new InvalidOperationException("Oversize PNG metadata unexpectedly passed the pixel budget");
        }
        catch (NotSupportedException error)
        {
            Check(error.Message.Contains("64", StringComparison.Ordinal), "400MP PNG is rejected by the metadata pixel budget before decoding");
        }
        Check(Errors.Count == 0, "No asynchronous dispatcher errors");
        Console.WriteLine($"PASS PNG performance: {_checks} invariants; timing is reported without flaky machine-dependent thresholds.");
    }

    private static async Task CheckContainedWorkerBarrierAsync(string image, string fixtureRoot)
    {
        var executable = Path.Combine(AppContext.BaseDirectory, "QuickPreview.exe");
        var eofOutput = Path.Combine(fixtureRoot, "contained-eof-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(eofOutput);
        using (var worker = StartContainedWorker(executable, image, eofOutput))
        {
            try
            {
                await Task.Delay(250);
                Check(!worker.HasExited && !Directory.EnumerateFileSystemEntries(eofOutput).Any(),
                    "Contained worker waits for the parent start marker without decoding or writing output");
                worker.StandardInput.Close();
                await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Check(worker.ExitCode == 2 && !Directory.EnumerateFileSystemEntries(eofOutput).Any(),
                    "Contained worker exits on parent stdin EOF without reading the selected file");
            }
            finally { await StopWorkerAsync(worker); }
        }

        var wrongOutput = Path.Combine(fixtureRoot, "contained-wrong-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(wrongOutput);
        using (var worker = StartContainedWorker(executable, image, wrongOutput))
        {
            try
            {
                await worker.StandardInput.WriteLineAsync("wrong-start-marker");
                worker.StandardInput.Close();
                await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Check(worker.ExitCode == 2 && !Directory.EnumerateFileSystemEntries(wrongOutput).Any(),
                    "Contained worker rejects an invalid start marker without decode output");
            }
            finally { await StopWorkerAsync(worker); }
        }

        var successOutput = Path.Combine(fixtureRoot, "contained-success-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(successOutput);
        var jobType = typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker+PreviewJob", true)!;
        using var job = (IDisposable)Activator.CreateInstance(jobType, nonPublic: true)!;
        using (var worker = StartContainedWorker(executable, image, successOutput))
        {
            try
            {
                // Use the real production job object. No start marker is sent if
                // its CPU/memory/lifetime policy could not contain this child.
                jobType.GetMethod("Assign", BindingFlags.Instance | BindingFlags.Public)!.Invoke(job, new object[] { worker });
                Check(!File.Exists(Path.Combine(successOutput, "result.json")),
                    "Parent attaches the real resource job before releasing the decoder start barrier");
                await worker.StandardInput.WriteLineAsync("QuickPreview-job-ready");
                worker.StandardInput.Close();
                await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                using var result = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(successOutput, "result.json")));
                var decoded = new BitmapImage();
                decoded.BeginInit(); decoded.CacheOption = BitmapCacheOption.OnLoad;
                decoded.UriSource = new Uri(Path.Combine(successOutput, "preview.png")); decoded.EndInit();
                Check(worker.ExitCode == 0 && result.RootElement.GetProperty("Success").GetBoolean() &&
                    decoded.PixelWidth == 302 && decoded.PixelHeight == 380,
                    "Correct parent marker releases a successfully contained PNG decode");
            }
            finally { await StopWorkerAsync(worker); }
        }
    }

    private static Process StartContainedWorker(string executable, string image, string output)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var argument in new[] { "--preview-worker-contained", "native-image", image, output })
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start own contained-worker fixture");
    }

    private static async Task StopWorkerAsync(Process worker)
    {
        if (!worker.HasExited) worker.Kill(entireProcessTree: true);
        await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static async Task<List<double>> SampleAsync(Func<Task> action)
    {
        var values = new List<double>();
        for (var index = 0; index < _iterations; index++)
        {
            var timer = Stopwatch.StartNew();
            await action();
            values.Add(timer.Elapsed.TotalMilliseconds);
        }
        return values;
    }
    private static object Summarize(IReadOnlyList<double> values)
    {
        var repeated = values.Skip(1).OrderBy(value => value).ToArray();
        return new { FirstMs = values[0], RepeatedP50Ms = repeated.Length % 2 == 0
            ? (repeated[repeated.Length / 2 - 1] + repeated[repeated.Length / 2]) / 2
            : repeated[repeated.Length / 2], SamplesMs = values };
    }
    private static async Task<object?> CallAsync(Type service, string method, params object[] arguments)
    {
        Task task;
        try { task = (Task)service.GetMethod(method, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(null, arguments)!; }
        catch (TargetInvocationException error) when (error.InnerException is not null) { throw error.InnerException; }
        await task;
        return task.GetType().GetProperty("Result")?.GetValue(task);
    }
    private static async Task ExpectAsync<T>(Func<Task> action, string label) where T : Exception
    {
        try { await action(); }
        catch (T) { Check(true, label); return; }
        throw new InvalidOperationException("FAIL: " + label);
    }
    private static void Check(bool success, string label, bool quiet = false)
    {
        if (!success) throw new InvalidOperationException("FAIL: " + label);
        _checks++;
        if (!quiet) Console.WriteLine("PASS: " + label);
    }
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static uint Crc(ReadOnlySpan<byte> bytes)
    {
        var value = uint.MaxValue;
        foreach (var item in bytes)
        {
            value ^= item;
            for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
        }
        return ~value;
    }
    private static Fixture WriteScreenshot(string path, int width, int height)
    {
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(242, 242, 246)), null, new Rect(0, 0, width, height));
            var scale = Math.Max(0.01, Math.Min(width / 302d, height / 380d));
            context.PushTransform(new ScaleTransform(scale, scale));
            context.DrawRoundedRectangle(Brushes.White, new Pen(new SolidColorBrush(Color.FromRgb(216, 216, 222)), 1), new Rect(12, 12, 278, 356), 14, 14);
            context.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(232, 232, 237)), null, new Rect(28, 29, 246, 36), 8, 8);
            var title = new FormattedText("Preview screenshot", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 14, Brushes.Black, 1);
            context.DrawText(title, new Point(43, 36));
            for (var row = 0; row < 7; row++)
            {
                var y = 86 + row * 32;
                context.DrawRoundedRectangle(new SolidColorBrush(row % 2 == 0 ? Color.FromRgb(228, 230, 238) : Color.FromRgb(246, 246, 249)),
                    null, new Rect(28, y, 246, 25), 5, 5);
                var label = new FormattedText("Original row " + (row + 1), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 10, Brushes.DimGray, 1);
                context.DrawText(label, new Point(38, y + 5));
            }
            context.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0, 122, 255)), null, new Rect(183, 327, 90, 26), 6, 6);
            context.Pop();
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(path)) encoder.Save(stream);
        return new Fixture(path, Path.GetFileNameWithoutExtension(path), width, height);
    }
    private sealed record Fixture(string Path, string Name, int Width, int Height);
    private sealed class FirstFrame : IDisposable
    {
        private readonly MainWindow _window;
        private readonly string _name;
        private Stopwatch? _clock;
        internal TaskCompletionSource<double> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal FirstFrame(MainWindow window, string name) { _window = window; _name = name; CompositionTarget.Rendering += Render; }
        internal void Start(Stopwatch clock) => _clock = clock;
        private void Render(object? sender, EventArgs args)
        {
            if (_clock is null || !_window.IsVisible || _window.Opacity <= .01 ||
                !IsWindowVisible(new WindowInteropHelper(_window).Handle)) return;
            if (!((FrameworkElement)_window.FindName("ImageView")).IsVisible || ((Image)_window.FindName("PreviewImage")).Source is null ||
                ((TextBlock)_window.FindName("FileNameText")).Text != _name)
            { Ready.TrySetException(new InvalidOperationException("First visible frame did not contain the requested PNG")); return; }
            Ready.TrySetResult(_clock.Elapsed.TotalMilliseconds);
        }
        public void Dispose() => CompositionTarget.Rendering -= Render;
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    }
}
