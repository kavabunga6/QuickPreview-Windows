using System.Diagnostics;
using System.IO;
using System.Text.Json;
using QuickPreview;

// This console app doubles as a disposable, deliberately slow/failed decoder.
// It never loads an application, opens a window, or requires real Explorer input.
var memory = args.Length is 3 or 4 && args[0] == "--preview-worker-memory-v1";
if (memory || args.Length == 4 && args[0] == "--preview-worker-contained")
{
    if (memory && args[2].EndsWith(".bin", StringComparison.Ordinal)) return 2; // legacy launcher
    if (Console.ReadLine() != "QuickPreview-job-ready") return 2;
    var action = Path.GetFileNameWithoutExtension(args[2]);
    if (action == "hang") await Task.Delay(TimeSpan.FromMinutes(1));
    if (action == "largepayload") Console.WriteLine("QPDATA01 16777217");
    if (action is "malformed" or "oversize" or "fallback" or "partial" or "short" or "repeat")
    {
        Console.WriteLine(action switch
        {
            "malformed" => new string('x', 64),
            "oversize" => "QPBGR01 16000 16000",
            _ => "QPBGR01 1 1"
        });
        if (Console.ReadLine() is null) return 1;
        if (action == "partial") await Task.Delay(TimeSpan.FromMinutes(1));
        if (action == "repeat")
        {
            Console.WriteLine("QPBGR01 2 2");
            if (Console.ReadLine() is null) return 1;
            Console.WriteLine("QPBGR01 3 3");
        }
        if (action is "fallback" or "short")
        {
            // An unfilled section must give way to a bounded in-pipe fallback.
            Console.WriteLine("QPRAW01 1 1");
            var output = Console.OpenStandardOutput();
            output.Write(new byte[] { 70, 120, 195, 255 }, 0, action == "short" ? 2 : 4);
            output.Flush();
            if (action == "short") return 0;
        }
    }
    var result = new
    {
        Success = action is "ok" or "fallback" or "missing", SharedPixels = action == "missing", Summary = "test", Kind = args[1], ProtocolVersion = 1,
        Unsupported = action == "unsupported", InfrastructureFailure = action == "infrastructure",
        Error = action
    };
    if (memory) Console.WriteLine("QPRESULT1 " + JsonSerializer.Serialize(result));
    else await File.WriteAllTextAsync(Path.Combine(args[3], "result.json"), JsonSerializer.Serialize(result));
    return result.Success ? 0 : 1;
}

var temp = Path.Combine(Path.GetTempPath(), "QuickPreview.WorkerTest." + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(temp);
Environment.SetEnvironmentVariable("TEMP", temp);
Environment.SetEnvironmentVariable("TMP", temp);
Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", Environment.ProcessPath);
if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), temp, StringComparison.OrdinalIgnoreCase))
    throw new Exception("Test requires a dedicated temporary directory");
var checks = 0;
var executable = Environment.ProcessPath!;
var root = Path.Combine(temp, "QuickPreview");
var csharp = Path.Combine(root, "renders");
var rust = Path.Combine(root, "rust-renders");
try
{
    var gate = IsolatedPreviewWorker.WorkerGate;
    File.WriteAllText(root, "block folder creation");
    foreach (var backend in new[] { false, true })
    {
        await Expect<IOException>(() => Run("ok", backend), "workspace creation failure");
        Check(gate.CurrentCount == 1, "failed workspace releases the shared gate");
    }
    File.Delete(root);
    await Expect<WorkerUnavailableException>(() => Run("ok", true, launcher: Path.Combine(temp, "missing.exe")),
        "missing worker executable is an infrastructure failure");
    await Expect<NotSupportedException>(() => Run("hang", false, timeoutMs: 120), "slow decoder hits timeout");
    Check(gate.CurrentCount == 1 && WorkerProcess.ActiveCount == 0, "timeout terminates child and releases gate");

    using (var cancellation = new CancellationTokenSource())
    {
        var pending = Run("hang", false, cancellation.Token);
        var timer = Stopwatch.StartNew();
        while (WorkerProcess.ActiveCount == 0 && timer.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(10);
        Check(WorkerProcess.ActiveCount == 1 && WorkerProcess.OldestRequestAge > TimeSpan.Zero, "worker diagnostics track one active request");
        cancellation.Cancel();
        await Expect<OperationCanceledException>(() => pending, "cancel hung thumbnail");
        Check(await Run("ok", true) == "test", "next worker can run immediately");
        Check(WorkerProcess.ActiveCount == 0 && WorkerProcess.OldestRequestAge == TimeSpan.Zero, "worker and request metrics reset");
    }

    var token = CancellationToken.None;
    var stalledPhoto = Path.Combine(temp, "hang.jpg");
    File.WriteAllBytes(stalledPhoto, new byte[] { 1, 2, 3 });
    Check(WorkerProcess.DecodeBudget("pdf", stalledPhoto).TotalSeconds == 20 &&
        WorkerProcess.DecodeBudget("native-image", stalledPhoto).TotalSeconds == 3 &&
        WorkerProcess.DecodeBudget("native-image", stalledPhoto, true).TotalSeconds == 1, "Local JPEG budgets");
    Task<RenderedPreview?> Jpeg(string name)
    {
        var path = Path.Combine(temp, name + ".jpg");
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        return RustPreviewBackend.TryImageAsync("native-image", path, token);
    }
    await Expect<InvalidDataException>(() => Jpeg("malformed"), "reject unbounded section request");
    await Expect<NotSupportedException>(() => Jpeg("oversize"), "reject excessive pixel count before mapping");
    await Expect<InvalidDataException>(() => Jpeg("missing"), "reject shared result without a mapping");
    await Expect<InvalidDataException>(() => Jpeg("short"), "truncated raw reply rejected");
    await Expect<InvalidDataException>(() => Jpeg("repeat"), "limit failed section retries");
    await Expect<InvalidDataException>(() => RustPreviewBackend.TryPayloadAsync("text", Pdf("largepayload"), token),
        "reject oversized data header before allocating a buffer");
    await Expect<NotSupportedException>(() => Jpeg("partial"), "deadline covers stalled section writer");
    Check(gate.CurrentCount == 1 && WorkerProcess.ActiveCount == 0, "section errors leave no pending worker");
    var fallback = await Jpeg("fallback");
    var pixelBytes = new byte[4];
    fallback!.Image.CopyPixels(pixelBytes, 4, 0);
    Check(pixelBytes.SequenceEqual(new byte[] { 70, 120, 195, 255 }), "failed WIC writes never replace successful pipe fallback");
    var stalledWatch = Stopwatch.StartNew();
    await Expect<NotSupportedException>(() => RustPreviewBackend.TryPrefetchImageAsync("native-image", stalledPhoto, token),
        "stalled prefetch terminates");
    Check(stalledWatch.Elapsed < TimeSpan.FromSeconds(3) && gate.CurrentCount == 1 && WorkerProcess.ActiveCount == 0,
        "stalled prefetch does not monopolize the worker");
    await Expect<NotSupportedException>(() => RustPreviewBackend.TryImageAsync("native-image", stalledPhoto, token),
        "stalled foreground JPEG terminates");
    Check(await Run("ok", true) == "test", "next selection runs after JPEG timeout");
    if (args.Length == 2 && args[0] == "--real-worker")
    {
        var decoder = args[1];
        foreach (var format in new[] { "png", "jpg" })
        {
            var path = Path.Combine(temp, "generated." + format);
            var pixel = System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96, 96,
                System.Windows.Media.PixelFormats.Bgr24, null, new byte[] { 70, 120, 195 }, 3);
            System.Windows.Media.Imaging.BitmapEncoder encoder = format == "png"
                ? new System.Windows.Media.Imaging.PngBitmapEncoder() : new System.Windows.Media.Imaging.JpegBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(pixel));
            using (var stream = File.Create(path)) encoder.Save(stream);
            var result = await WorkerProcess.RunAsync(Path.GetFullPath(decoder), "native-image", path, false,
                TimeSpan.FromSeconds(15), null, (directory, status) =>
                    IsolatedPreviewWorker.DecodeTransport(Path.Combine(directory, format == "png" ? "preview.bgra" : "preview.png"), token), token);
            Check(result is { PixelWidth: 1, PixelHeight: 1, IsFrozen: true }, "real local " + format + " after cancelled child");
            Check(!Directory.EnumerateDirectories(csharp).Any(), format + " session including config files is removed");
            var thumbnailKind = format == "png" ? "artwork" : "system-thumbnail";
            try
            {
                var preview = await WorkerProcess.RunAsync(Path.GetFullPath(decoder), thumbnailKind, path, false,
                    TimeSpan.FromSeconds(2), null, (directory, status) =>
                        IsolatedPreviewWorker.DecodeTransport(Path.Combine(directory, "preview.png"), token), token);
                Check(preview is { IsFrozen: true }, thumbnailKind + " uses an isolated thumbnail process");
            }
            catch (NotSupportedException error) when (error.Message == "Эскиз недоступен.")
            { Check(true, thumbnailKind + " handled missing optional Shell artwork"); }
            Check(WorkerProcess.ActiveCount == 0 && !Directory.EnumerateDirectories(csharp).Any(),
                thumbnailKind + " cleanup");
        }
    }
    var badExecutable = Pdf("corrupt-worker") + ".exe";
    File.WriteAllText(badExecutable, "Not an executable");
    Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", badExecutable);
    Check(await RustPdfPreview.TryOpenAsync(Pdf("sample"), token) is null, "invalid worker binary allows PDF fallback");
    Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", executable);
    foreach (var name in new[] { "unsupported", "infrastructure" })
        Check(await RustPdfPreview.TryOpenAsync(Pdf(name), token) is null, name + " allows fallback");
    foreach (var name in new[] { "damaged", "denied", "overbudget" })
        await Expect<NotSupportedException>(() => RustPdfPreview.TryOpenAsync(Pdf(name), token), name + " does not fall back");
    await Expect<OperationCanceledException>(() => RustPdfPreview.TryOpenAsync(Pdf("cancel"), new CancellationToken(true)), "no fallback on cancellation");
    var large = Pdf("unsupported");
    using (var stream = File.OpenWrite(large)) stream.SetLength(256L * 1024 * 1024 + 1);
    await Expect<NotSupportedException>(() => RustPdfPreview.TryOpenAsync(large, token), "oversized PDF rejected even with unsupported worker");
    File.Delete(large);

    foreach (var parent in new[] { csharp, rust })
    {
        Check(!Directory.EnumerateDirectories(parent).Any(), "all finished workers cleaned up");
        var old = Session(parent, old: true);
        var fresh = Session(parent, old: false);
        var unrelated = Session(parent, old: true, name: "unrelated");
        var unknown = Session(parent, old: true);
        File.WriteAllText(Path.Combine(unknown, "keep.txt"), "not produced by QuickPreview");
        Age(unknown);
        using (var live = new WorkerWorkspace(parent == rust))
        {
            File.WriteAllText(Path.Combine(live.Location, "preview.bgra"), "synthetic");
            Age(live.Location);
            Check(WorkerWorkspace.GetTemporaryBytes() > 0, "workspace disk usage tracked");
            await WorkerWorkspace.SweepAsync();
            Check(!Directory.Exists(old) && Directory.Exists(fresh), "only old valid session removed");
            Check(File.Exists(Path.Combine(unknown, "keep.txt")) && Directory.Exists(unrelated), "unknown content and names preserved");
            Check(File.Exists(Path.Combine(live.Location, "preview.bgra")), "open lease prevents startup cleanup");
        }
        var link = Session(parent, old: true);
        var linkedTarget = Path.Combine(temp, "outside.txt");
        File.WriteAllText(linkedTarget, "outside");
        try
        {
            File.CreateSymbolicLink(Path.Combine(link, "preview.bgra"), linkedTarget);
            Age(link);
            await WorkerWorkspace.SweepAsync();
            Check(File.Exists(linkedTarget) && File.Exists(Path.Combine(link, "result.json")),
                "session with link skipped without partial deletion");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || ex is IOException && (ex.HResult & 0xFFFF) == 1314)
        {
            Console.WriteLine("SKIP: file symlink creation unavailable.");
        }
        var retry = new WorkerWorkspace(parent == rust);
        var file = Path.Combine(retry.Location, "preview.bgra");
        using (var locked = File.Create(file))
        {
            retry.Dispose();
            Check(Directory.Exists(retry.Location), "temporarily locked session not removed prematurely");
        }
        for (var i = 0; i < 50 && Directory.Exists(retry.Location); i++) await Task.Delay(20);
        Check(!Directory.Exists(retry.Location), "cleanup retry succeeds after lock release");
    }
    Check(WorkerWorkspace.CleanupFailures > 0, "failed cleanup counted");
    Console.WriteLine($"Passed {checks} worker lifecycle checks.");
    return 0;
}
finally
{
    if (Path.TrimEndingDirectorySeparator(Path.GetTempPath()) == temp)
        Directory.Delete(temp, true);
}

string Pdf(string action)
{
    var path = Path.Combine(temp, action + ".pdf");
    File.WriteAllText(path, "synthetic");
    return path;
}
Task<string?> Run(string action, bool native, CancellationToken token = default, int timeoutMs = 5000, string? launcher = null) =>
    WorkerProcess.RunAsync(launcher ?? executable, native ? "native-image" : "artwork",
        Path.Combine(temp, action + ".bin"), native, TimeSpan.FromMilliseconds(timeoutMs), null,
        (directory, status) => status.Summary, token);

static void Age(string path) => Directory.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-2));
static string Session(string parent, bool old, string? name = null)
{
    var path = Directory.CreateDirectory(Path.Combine(parent, name ?? Guid.NewGuid().ToString("N"))).FullName;
    File.WriteAllText(Path.Combine(path, "result.json"), "test");
    if (old) Age(path);
    return path;
}
void Check(bool ok, string description)
{
    if (!ok) throw new Exception("FAILED: " + description);
    checks++;
    Console.WriteLine("PASS: " + description);
}
async Task Expect<T>(Func<Task> action, string description) where T : Exception
{
    try { await action(); } catch (T) { Check(true, description); return; }
    throw new Exception("FAILED: " + description);
}
