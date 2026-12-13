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
    private static readonly List<object> CacheMeasurements = new();
    private static readonly List<Exception> Errors = new();
    private static int _exit, _checks;
    private static string _label = "baseline";
    private static int _iterations = 5;
    private static bool _cacheMiss;

    [STAThread]
    private static int Main(string[] args)
    {
        _label = args.FirstOrDefault(value => !value.StartsWith("--", StringComparison.Ordinal)) ?? "baseline";
        _cacheMiss = args.Contains("--cache-miss", StringComparer.Ordinal);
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
                    CacheMode = _cacheMiss ? "UI: cleared before every request; Decode: always cache miss" :
                        "UI: production cache policy, if available; Decode: always cache miss",
                    Measurements, CacheMeasurements, Errors = Errors.Select(error => error.ToString()).ToArray()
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
            WriteScreenshot(Path.Combine(root, "Screenshot-like-1920x1080.png"), 1920, 1080),
            WritePixels(Path.Combine(root, "Detailed-alpha-1920x1080.png"), 1920, 1080, detailed: true),
            WritePixels(Path.Combine(root, "Gradient-alpha-4000x3000.png"), 4000, 3000, detailed: false)
        };
        Check(new FileInfo(fixtures[2].Path).Length is >= 1_000_000 and < 3_000_000,
            "Detailed original PNG reproduces the reported under-3MB input size");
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
                    if (_cacheMiss) ClearImageCache();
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
                    CheckPixels(image!, fixture, quiet: index > 0);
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
                    ClearImageCache();
                    var result = await CallAsync(NativeImages, "LoadAsync", fixture.Path, CancellationToken.None);
                    var bitmap = (BitmapSource)result!.GetType().GetProperty("Image")!.GetValue(result)!;
                    if (!bitmap.IsFrozen || bitmap.PixelWidth != fixture.Width || bitmap.PixelHeight != fixture.Height)
                        throw new InvalidOperationException("Native PNG decode changed dimensions or returned an unfrozen bitmap");
                    CheckPixels(bitmap, fixture, quiet: true);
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
        var corrupt = Path.Combine(root, "Corrupt-original.png");
        File.WriteAllText(corrupt, "Original invalid PNG fixture, not an image.");
        await ExpectAsync<NotSupportedException>(() => CallAsync(NativeImages, "LoadAsync", corrupt, CancellationToken.None),
            "Corrupt PNG is rejected without terminating the preview host");
        var recovered = await CallAsync(NativeImages, "LoadAsync", fixtures[2].Path, CancellationToken.None);
        CheckPixels((BitmapSource)recovered!.GetType().GetProperty("Image")!.GetValue(recovered)!, fixtures[2]);
        await CheckPngVariantsAsync(root);
        CheckRawTransport(root);
        await CheckImageCacheAsync(root, fixtures);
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
                var transport = Path.Combine(successOutput, "preview.bgra");
                Check(File.Exists(transport) && !File.Exists(Path.Combine(successOutput, "preview.png")),
                    "Native PNG returns bounded pixels without recompressing an intermediate PNG");
                var decoder = typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker", true)!
                    .GetMethod("DecodeTransport", BindingFlags.Static | BindingFlags.NonPublic)!;
                var decoded = (BitmapSource)decoder.Invoke(null, new object[] { transport, CancellationToken.None })!;
                Check(worker.ExitCode == 0 && result.RootElement.GetProperty("Success").GetBoolean() &&
                    decoded.PixelWidth == 302 && decoded.PixelHeight == 380 && decoded.IsFrozen,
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

    private static void ClearImageCache()
    {
        var type = typeof(App).Assembly.GetType("QuickPreview.RenderedPreviewCache");
        if (type is null) return; // Supports the same benchmark on the pre-cache baseline.
        const BindingFlags all = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var shared = type.GetProperty("Shared", all)?.GetValue(null) ?? type.GetField("Shared", all)?.GetValue(null);
        if (shared is null) throw new InvalidOperationException("Production image cache has no Shared instance");
        type.GetMethod("Clear", all)!.Invoke(shared, null);
    }

    private static async Task CheckImageCacheAsync(string root, IReadOnlyList<Fixture> fixtures)
    {
        if (typeof(App).Assembly.GetType("QuickPreview.RenderedPreviewCache") is null) return;
        ClearImageCache();
        var a = Path.Combine(root, "Cache-A-detailed.png");
        var b = Path.Combine(root, "Cache-B-small.png");
        var c = Path.Combine(root, "Cache-C-large.png");
        var d = Path.Combine(root, "Cache-D-small.png");
        File.Copy(fixtures[2].Path, a, overwrite: true);
        File.Copy(fixtures[0].Path, b, overwrite: true);
        File.Copy(fixtures[3].Path, c, overwrite: true);
        File.Copy(fixtures[0].Path, d, overwrite: true);
        async Task<BitmapSource> Load(string path, CancellationToken token = default)
        {
            var result = await CallAsync(NativeImages, "LoadAsync", path, token);
            return (BitmapSource)result!.GetType().GetProperty("Image")!.GetValue(result)!;
        }
        var originalA = await Load(a);
        var originalB = await Load(b);
        var gate = (SemaphoreSlim)typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker", true)!
            .GetField("Gate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var cachedLoad = new List<double>();
        await gate.WaitAsync();
        try
        {
            for (var index = 0; index < _iterations; index++)
            {
                var clock = Stopwatch.StartNew();
                var cached = await Load(a).WaitAsync(TimeSpan.FromSeconds(3));
                cachedLoad.Add(clock.Elapsed.TotalMilliseconds);
                Check(ReferenceEquals(originalA, cached),
                    "A → B → A reuses the same decoded bitmap without entering the occupied decoder gate", quiet: index > 0);
            }
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            await ExpectAsync<OperationCanceledException>(() => Load(a, canceled.Token),
                "A canceled request cannot deliver an otherwise valid cached image");
        }
        finally { gate.Release(); }
        using (var unlocked = new FileStream(a, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check(unlocked.CanWrite, "Cached images retain no source-file lock");
        _ = await Load(c);
        Check(ReferenceEquals(originalA, await Load(a)), "Loading C retains recently used A in the three-image cache");
        Check(ReferenceEquals(originalB, await Load(b)), "Current, previous and next images fit in the shared byte budget");
        _ = await Load(a); _ = await Load(c); _ = await Load(d);
        Check(!ReferenceEquals(originalB, await Load(b)), "A fourth result evicts least-recently-used B and B decodes again");

        var oldModified = File.GetLastWriteTimeUtc(a);
        WritePng(BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null,
            new byte[] { 200, 60, 80, 255, 40, 150, 210, 128 }, 8), a);
        File.SetLastWriteTimeUtc(a, oldModified.AddSeconds(3));
        var modified = await Load(a);
        Check(!ReferenceEquals(originalA, modified) && modified.PixelWidth == 2 && modified.PixelHeight == 1,
            "Editing the same source path invalidates the previously decoded bitmap");
        CheckPixels(modified, new Fixture(a, "Modified cached PNG", 2, 1, new[]
        {
            new PixelSample(0, 0, 200, 60, 80, 255), new PixelSample(1, 0, 40, 150, 210, 128)
        }));
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            await ExpectAsync<OperationCanceledException>(() => Load(a, canceled.Token),
                "Cancellation also rejects the replacement cache entry instead of returning stale pixels");
        }
        Check(ReferenceEquals(modified, await Load(a)), "Canceled lookup leaves the current cached pixels available to the next valid request");
        CacheMeasurements.Add(new
        {
            Fixture = fixtures[2].Name, Bytes = new FileInfo(fixtures[2].Path).Length,
            CachedLoadMs = Summarize(cachedLoad), DecoderGateHeldDuringSamples = true,
            Capacity = "up to three images, 128 MiB production budget"
        });
        Console.WriteLine("CACHE=" + JsonSerializer.Serialize(CacheMeasurements[^1]));
        ClearImageCache();
    }

    private static async Task CheckPngVariantsAsync(string root)
    {
        var palettePath = Path.Combine(root, "Original palette-alpha.png");
        var palette = new BitmapPalette(new[] { Colors.Red, Color.FromArgb(128, 0, 255, 0), Color.FromArgb(0, 0, 0, 255) });
        WritePng(BitmapSource.Create(3, 1, 96, 96, PixelFormats.Indexed8, palette, new byte[] { 0, 1, 2 }, 3), palettePath);
        var paletteResult = await CallAsync(NativeImages, "LoadAsync", palettePath, CancellationToken.None);
        var palettePixels = (BitmapSource)paletteResult!.GetType().GetProperty("Image")!.GetValue(paletteResult)!;
        CheckPixels(palettePixels, new Fixture(palettePath, "Palette PNG", 3, 1, new[]
        {
            new PixelSample(0, 0, 0, 0, 255, 255), new PixelSample(1, 0, 0, 255, 0, 128),
            new PixelSample(2, 0, 255, 0, 0, 0)
        }));

        var grayPath = Path.Combine(root, "Original 16-bit-gray.png");
        var grayBytes = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(grayBytes.AsSpan(2), 32768);
        BinaryPrimitives.WriteUInt16LittleEndian(grayBytes.AsSpan(4), 65535);
        WritePng(BitmapSource.Create(3, 1, 96, 96, PixelFormats.Gray16, null, grayBytes, 6), grayPath);
        Check(File.ReadAllBytes(grayPath)[24] == 16, "Original grayscale PNG really has 16-bit channels");
        var grayResult = await CallAsync(NativeImages, "LoadAsync", grayPath, CancellationToken.None);
        var grayPixels = (BitmapSource)grayResult!.GetType().GetProperty("Image")!.GetValue(grayResult)!;
        CheckPixels(grayPixels, new Fixture(grayPath, "16-bit grayscale PNG", 3, 1, new[]
        {
            new PixelSample(0, 0, 0, 0, 0, 255), new PixelSample(2, 0, 255, 255, 255, 255)
        }));

        var exifPath = Path.Combine(root, "Original EXIF-rotated.png");
        _ = WriteScreenshot(exifPath, 24, 16);
        var originalPng = File.ReadAllBytes(exifPath);
        var tiff = new byte[] { 73, 73, 42, 0, 8, 0, 0, 0, 1, 0, 18, 1, 3, 0, 1, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0 };
        var exifChunk = new byte[12 + tiff.Length];
        BinaryPrimitives.WriteUInt32BigEndian(exifChunk, (uint)tiff.Length);
        new byte[] { 101, 88, 73, 102 }.CopyTo(exifChunk, 4);
        tiff.CopyTo(exifChunk.AsSpan(8));
        BinaryPrimitives.WriteUInt32BigEndian(exifChunk.AsSpan(8 + tiff.Length), Crc(exifChunk.AsSpan(4, 4 + tiff.Length)));
        using (var output = File.Create(exifPath))
        {
            output.Write(originalPng.AsSpan(0, 33)); output.Write(exifChunk); output.Write(originalPng.AsSpan(33));
        }
        var before = Hash(exifPath);
        var rotated = await CallAsync(NativeImages, "LoadAsync", exifPath, CancellationToken.None);
        var rotatedPixels = (BitmapSource)rotated!.GetType().GetProperty("Image")!.GetValue(rotated)!;
        Check(rotatedPixels.PixelWidth == 16 && rotatedPixels.PixelHeight == 24 && Hash(exifPath) == before,
            "PNG eXIf orientation 6 rotates the preview without modifying source bytes");
    }

    private static void WritePng(BitmapSource source, string path)
    {
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(source));
        using var output = File.Create(path); encoder.Save(output);
    }

    private static void CheckRawTransport(string root)
    {
        var valid = new byte[36];
        new byte[] { 81, 80, 66, 71, 82, 48, 49, 0 }.CopyTo(valid, 0);
        BinaryPrimitives.WriteInt32LittleEndian(valid.AsSpan(8), 1);
        BinaryPrimitives.WriteInt32LittleEndian(valid.AsSpan(12), 1);
        BinaryPrimitives.WriteInt64LittleEndian(valid.AsSpan(16), BitConverter.DoubleToInt64Bits(96));
        BinaryPrimitives.WriteInt64LittleEndian(valid.AsSpan(24), BitConverter.DoubleToInt64Bits(96));
        valid[32] = 37; valid[33] = 94; valid[34] = 231; valid[35] = 255;
        var path = Path.Combine(root, "Original transport fixture.bgra");
        var reader = typeof(App).Assembly.GetType("QuickPreview.PreviewBitmapTransport", true)!
            .GetMethod("Read", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
        void Reject(byte[] data, string label)
        {
            File.WriteAllBytes(path, data);
            try { reader.Invoke(null, new object[] { path, CancellationToken.None }); }
            catch (TargetInvocationException failure) when (failure.InnerException is IOException or InvalidDataException or NotSupportedException)
            { Check(true, label); return; }
            throw new InvalidOperationException("FAIL: " + label);
        }
        var invalidSignature = (byte[])valid.Clone(); invalidSignature[0] = 0;
        Reject(invalidSignature, "Pixel transport rejects an invalid signature");
        var invalidDimensions = (byte[])valid.Clone(); BinaryPrimitives.WriteInt32LittleEndian(invalidDimensions.AsSpan(8), int.MaxValue);
        Reject(invalidDimensions, "Pixel transport rejects huge dimensions before raster allocation");
        Reject(valid[..^1], "Pixel transport rejects truncated pixel data");
        Reject(valid.Concat(new byte[] { 0 }).ToArray(), "Pixel transport rejects trailing data");
        var zeroDpi = (byte[])valid.Clone(); BinaryPrimitives.WriteInt64LittleEndian(zeroDpi.AsSpan(16), 0);
        Reject(zeroDpi, "Pixel transport rejects zero DPI");
        var nanDpi = (byte[])valid.Clone(); BinaryPrimitives.WriteInt64LittleEndian(nanDpi.AsSpan(24), BitConverter.DoubleToInt64Bits(double.NaN));
        Reject(nanDpi, "Pixel transport rejects non-finite DPI");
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
    private static Fixture WritePixels(string path, int width, int height, bool detailed)
    {
        var pixels = new byte[width * height * 4];
        uint state = 0xC0FFEEu;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            state ^= state << 13; state ^= state >> 17; state ^= state << 5;
            var grain = detailed ? (int)(state & 31) : 0;
            var offset = (y * width + x) * 4;
            // Correlated grain over smooth color bands produces a deterministic,
            // detailed photograph-like compressed PNG rather than a tiny UI icon.
            pixels[offset] = (byte)(48 + x * 96 / width + grain);
            pixels[offset + 1] = (byte)(32 + y * 144 / height + grain);
            pixels[offset + 2] = (byte)(64 + (x + y) * 96 / (width + height) + grain);
            pixels[offset + 3] = detailed ? (byte)255 : (byte)(64 + x * 191 / (width - 1));
        }
        var samples = new[]
        {
            new PixelSample(0, 0, 37, 94, 231, 255),
            new PixelSample(width / 4, height / 3, 236, 144, 22, 128),
            new PixelSample(width / 2, height / 2, 200, 60, 80, 64),
            new PixelSample(width - 1, height - 1, 255, 255, 255, 0)
        };
        foreach (var sample in samples)
        {
            var offset = (sample.Y * width + sample.X) * 4;
            pixels[offset] = sample.B; pixels[offset + 1] = sample.G;
            pixels[offset + 2] = sample.R; pixels[offset + 3] = sample.A;
        }
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(source));
        using (var stream = File.Create(path)) encoder.Save(stream);
        return new Fixture(path, Path.GetFileNameWithoutExtension(path), width, height, samples);
    }

    private static void CheckPixels(BitmapSource bitmap, Fixture fixture, bool quiet = false)
    {
        if (fixture.Samples is null) return;
        BitmapSource premultiplied = bitmap.Format == PixelFormats.Pbgra32 ? bitmap :
            new FormatConvertedBitmap(bitmap, PixelFormats.Pbgra32, null, 0);
        var actual = new byte[4];
        foreach (var sample in fixture.Samples)
        {
            premultiplied.CopyPixels(new Int32Rect(sample.X, sample.Y, 1, 1), actual, 4, 0);
            var expected = new[] { sample.B * sample.A / 255d, sample.G * sample.A / 255d, sample.R * sample.A / 255d };
            if (actual[3] != sample.A || Enumerable.Range(0, 3).Any(channel => Math.Abs(actual[channel] - expected[channel]) > 1))
                throw new InvalidOperationException($"FAIL: {fixture.Name} pixel/alpha at {sample.X},{sample.Y}; BGRA={string.Join(',', actual)}");
        }
        Check(true, fixture.Name + ": opaque, partial and transparent pixels preserve color/alpha", quiet);
    }

    private sealed record PixelSample(int X, int Y, byte B, byte G, byte R, byte A);
    private sealed record Fixture(string Path, string Name, int Width, int Height, IReadOnlyList<PixelSample>? Samples = null);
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
