using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using QuickPreview;

internal static class Program
{
    private static readonly MethodInfo ReadTransport = typeof(App).Assembly.GetType("QuickPreview.PreviewBitmapTransport", true)!
        .GetMethod("Read", BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly List<Sample> Samples = new();
    private static readonly List<string> Checks = new();
    private static readonly List<string> Errors = new();
    private static readonly HashSet<string> Launched = new(StringComparer.Ordinal);
    private static Options? _options;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            _options = Options.Parse(args);
            Directory.CreateDirectory(_options.Output);
            RunAsync(_options).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error)
        {
            Errors.Add(error.ToString());
            Console.Error.WriteLine(error);
            return 1;
        }
        finally
        {
            if (_options is not null)
            {
                WriteReport(_options);
                Console.WriteLine("REPORT=" + Path.Combine(_options.Output, "comparison.json"));
            }
        }
    }

    private static async Task RunAsync(Options options)
    {
        var fixtureRoot = Path.Combine(options.Output, "fixtures");
        Directory.CreateDirectory(fixtureRoot);
        var fixtures = Fixtures.Create(fixtureRoot);
        Check(new FileInfo(fixtures[2].Path).Length is >= 1_000_000 and < 3_000_000, "Detailed fixture is an original PNG between 1 and 3 MB.");
        NativeMetrics.Prime();
        // Prime only the shared parent pixel reader, not either worker executable.
        var prime = Path.Combine(options.Output, "prime.bgra");
        using (var writer = new BinaryWriter(File.Create(prime)))
        {
            writer.Write(Encoding.ASCII.GetBytes("QPBGR01\0")); writer.Write(1); writer.Write(1);
            writer.Write(96d); writer.Write(96d); writer.Write(new byte[] { 0, 0, 0, 255 });
        }
        _ = ReadBitmap(prime);
        File.Delete(prime);
        var primeJson = Path.Combine(options.Output, "prime.json");
        await File.WriteAllTextAsync(primeJson, "{\"Success\":true,\"Summary\":\"parent only\"}");
        using (var document = JsonDocument.Parse(await File.ReadAllTextAsync(primeJson)))
            _ = document.RootElement.GetProperty("Success").GetBoolean();
        File.Delete(primeJson);
        await Task.Run(static () => { });

        var workers = new[] { new Worker("csharp", options.Baseline), new Worker("rust", options.Rust) };
        for (var fixtureIndex = 0; fixtureIndex < fixtures.Length; fixtureIndex++)
        {
            var fixture = fixtures[fixtureIndex];
            var sourceHash = Fixtures.Hash(fixture.Path);
            string? pixelHash = null;
            for (var iteration = 0; iteration < options.Runs; iteration++)
            {
                // AB/BA alternation is balanced across fixtures as well as pairs.
                var order = ((fixtureIndex + iteration + (options.RustFirst ? 1 : 0)) & 1) == 0 ? workers : workers.Reverse().ToArray();
                foreach (var worker in order)
                {
                    var result = await RunOneAsync(options.Output, worker, fixture.Path, fixture, iteration,
                        firstWorkerLaunch: Launched.Add(worker.Name), CancellationToken.None);
                    pixelHash ??= result.TransportSha256;
                    if (pixelHash != result.TransportSha256)
                        throw new InvalidDataException($"Decoded bytes differ for {fixture.Name}: {worker.Name}");
                    Samples.Add(result);
                    Console.WriteLine($"SAMPLE {fixture.Name} {worker.Name} #{iteration}: exit={result.WorkerExitMs:F2}ms ready={result.PixelsReadyMs:F2}ms cpu={result.TotalCpuMs:F3}ms jobPeak={result.JobPeakProcessMemoryBytes / 1048576d:F2}MiB");
                    await Task.Delay(20);
                }
            }
            Check(sourceHash == Fixtures.Hash(fixture.Path), fixture.Name + ": source bytes unchanged.");
            Check(true, fixture.Name + ": both workers return identical bounded, frozen pixel transport in every sample.");
        }

        if (!options.SkipGuards)
        {
            foreach (var worker in workers)
            {
                await CheckBarrierAsync(options.Output, worker, fixtures[0].Path);
                await CheckFailuresAsync(options.Output, worker, fixtureRoot, fixtures[3].Path);
            }
            var variants = new[] { Fixtures.WritePalette(fixtureRoot), Fixtures.WriteGray16(fixtureRoot) }
                .Concat(Enumerable.Range(1, 8).Select(orientation => Fixtures.WriteRotated(fixtureRoot, (ushort)orientation)));
            foreach (var fixture in variants)
            {
                var original = Fixtures.Hash(fixture.Path);
                string? expected = null;
                foreach (var worker in workers)
                {
                    var result = await RunOneAsync(options.Output, worker, fixture.Path, fixture, -1, false, CancellationToken.None);
                    expected ??= result.TransportSha256;
                    Check(expected == result.TransportSha256, fixture.Name + ": matching pixels in " + worker.Name);
                }
                Check(original == Fixtures.Hash(fixture.Path), fixture.Name + ": original remains unchanged.");
            }
            foreach (var path in new[] { Fixtures.WriteDownsampled(fixtureRoot), Fixtures.WriteThin(fixtureRoot) })
            {
                var original = Fixtures.Hash(path);
                Sample? expected = null;
                foreach (var worker in workers)
                {
                    var sample = await RunOneAsync(options.Output, worker, path, null, -1, false, CancellationToken.None);
                    Check(sample.Width > 0 && sample.Height > 0 && (long)sample.Width * sample.Height <= 16_000_000 &&
                        sample.Width <= 16384 && sample.Height <= 16384, Path.GetFileName(path) + ": bounded output in " + worker.Name);
                    expected ??= sample;
                    Check(sample.Width == expected.Width && sample.Height == expected.Height && sample.TransportSha256 == expected.TransportSha256,
                        Path.GetFileName(path) + ": dimensions and pixels match in " + worker.Name);
                }
                Check(original == Fixtures.Hash(path), Path.GetFileName(path) + ": source remains unchanged.");
            }
        }
        Check(Errors.Count == 0, "Comparison completed without errors.");
        Console.WriteLine($"PASS image worker comparison: {Checks.Count} checks, {Samples.Count} timed fresh-process samples.");
    }

    private static async Task<Sample> RunOneAsync(string outputRoot, Worker worker, string input, Fixture? expected,
        int iteration, bool firstWorkerLaunch, CancellationToken token, bool expectSuccess = true)
    {
        token.ThrowIfCancellationRequested();
        var output = NewSession(outputRoot);
        using var job = new ProductionJob();
        using var current = Process.GetCurrentProcess();
        var parentBefore = NativeMetrics.Cpu(current);
        var clock = Stopwatch.StartNew();
        using var process = Process.Start(StartInfo(worker.Executable, input, output)) ?? throw new IOException("Could not start own image worker.");
        // Hold the real process handle until all exit/resource counters are read.
        _ = process.SafeHandle;
        using var observationStop = new CancellationTokenSource();
        var observedMemory = NativeMetrics.ObserveMemoryAsync(process, observationStop.Token);
        try
        {
            job.Assign(process);
            token.ThrowIfCancellationRequested();
            await process.StandardInput.WriteLineAsync("QuickPreview-job-ready");
            process.StandardInput.Close();
            await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(20), token);
            var exitMs = clock.Elapsed.TotalMilliseconds;
            var resultPath = Path.Combine(output, "result.json");
            if (!File.Exists(resultPath) || new FileInfo(resultPath).Length > 64 * 1024) throw new InvalidDataException("Missing or oversized worker result.");
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath, token));
            var success = result.RootElement.GetProperty("Success").GetBoolean();
            var rawPath = Path.Combine(output, "preview.bgra");
            BitmapSource? bitmap = null;
            if (expectSuccess)
            {
                if (!success || process.ExitCode != 0) throw new InvalidDataException($"{worker.Name} rejected {Path.GetFileName(input)}: {result.RootElement}");
                if (File.Exists(Path.Combine(output, "preview.png"))) throw new InvalidDataException("PNG recompression is not the common transport.");
                bitmap = ReadBitmap(rawPath);
            }
            else if (success || process.ExitCode == 0 || File.Exists(rawPath))
                throw new InvalidDataException($"{worker.Name} unexpectedly accepted invalid PNG.");
            var readyMs = clock.Elapsed.TotalMilliseconds;
            var parentAfter = NativeMetrics.Cpu(current);
            var cpu = NativeMetrics.Cpu(process);
            observationStop.Cancel();
            var memory = await observedMemory;
            if (expected is not null) Fixtures.CheckPixels(bitmap!, expected);
            var transportHash = expectSuccess ? Fixtures.Hash(rawPath) : string.Empty;
            return new Sample(worker.Name, expected?.Name ?? Path.GetFileName(input), iteration, firstWorkerLaunch,
                expected?.Width ?? bitmap?.PixelWidth ?? 0, expected?.Height ?? bitmap?.PixelHeight ?? 0,
                new FileInfo(input).Length, exitMs, readyMs,
                cpu.UserCpuMs, cpu.KernelCpuMs, cpu.TotalCpuMs, cpu.CpuCycles,
                parentAfter.TotalCpuMs - parentBefore.TotalCpuMs,
                cpu.TotalCpuMs / Math.Max(exitMs, .0001) / Environment.ProcessorCount * 100,
                memory.PeakWorkingSetBytes, memory.PeakPrivateCommitBytes,
                job.PeakProcessMemoryBytes(), memory.SuccessfulSamples, memory.PostExitPeakAvailable, transportHash);
        }
        finally
        {
            observationStop.Cancel();
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await observedMemory;
            DeleteSession(outputRoot, output);
        }
    }

    private static async Task CheckBarrierAsync(string root, Worker worker, string image)
    {
        foreach (var marker in new string?[] { null, "wrong-start-marker" })
        {
            var output = NewSession(root);
            using var job = new ProductionJob();
            using var process = Process.Start(StartInfo(worker.Executable, image, output)) ?? throw new IOException("Worker not started.");
            try
            {
                job.Assign(process);
                await Task.Delay(250);
                Check(!process.HasExited && !Directory.EnumerateFileSystemEntries(output).Any(), worker.Name + ": waits behind the start barrier without reading/writing image data.");
                if (marker is not null) await process.StandardInput.WriteLineAsync(marker);
                process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Check(process.ExitCode == 2 && !Directory.EnumerateFileSystemEntries(output).Any(), worker.Name + ": EOF/wrong marker rejects startup without decode output.");
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                DeleteSession(root, output);
            }
        }
    }

    private static async Task CheckFailuresAsync(string root, Worker worker, string fixtureRoot, string largeImage)
    {
        var corrupt = Path.Combine(fixtureRoot, "Original-corrupt.png");
        File.WriteAllText(corrupt, "Original synthetic invalid PNG.");
        var huge = Fixtures.WriteOversized(fixtureRoot);
        foreach (var path in new[] { corrupt, huge })
        {
            var before = Fixtures.Hash(path);
            _ = await RunOneAsync(root, worker, path, null, -1, false, CancellationToken.None, expectSuccess: false);
            Check(before == Fixtures.Hash(path), worker.Name + ": rejects " + Path.GetFileName(path) + " without modifying it.");
        }
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        try
        {
            _ = await RunOneAsync(root, worker, largeImage, null, -1, false, canceled.Token);
            throw new InvalidOperationException("Pre-canceled request was not rejected.");
        }
        catch (OperationCanceledException) { Check(true, worker.Name + ": pre-canceled request cannot start a child."); }

        var output = NewSession(root);
        using var job = new ProductionJob();
        using var process = Process.Start(StartInfo(worker.Executable, largeImage, output)) ?? throw new IOException("Worker not started.");
        job.Assign(process);
        await Task.Delay(100);
        Check(!process.HasExited && !Directory.EnumerateFileSystemEntries(output).Any(),
            worker.Name + ": cancellation guard child is blocked before the marker.");
        job.Dispose(); // The production kill-on-close policy is the cancellation backstop.
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        // KILL_ON_JOB_CLOSE may report exit code zero. The still-open parent
        // stdin and the preceding blocked/alive assertion rule out normal EOF
        // or a completed decode; termination plus no output proves containment.
        Check(process.HasExited && !Directory.EnumerateFileSystemEntries(output).Any(),
            worker.Name + ": closing the production job terminates its contained child during startup/decode.");
        DeleteSession(root, output);
    }

    private static ProcessStartInfo StartInfo(string executable, string image, string output)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        foreach (var argument in new[] { "--preview-worker-contained", "native-image", Path.GetFullPath(image), output }) start.ArgumentList.Add(argument);
        return start;
    }

    private static BitmapSource ReadBitmap(string path)
    {
        try { return (BitmapSource)ReadTransport.Invoke(null, new object[] { path, CancellationToken.None })!; }
        catch (TargetInvocationException error) when (error.InnerException is not null) { throw error.InnerException; }
    }
    private static string NewSession(string root)
    {
        var directory = Path.GetFullPath(Path.Combine(root, "sessions", Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(directory);
        return directory;
    }
    private static void DeleteSession(string root, string directory)
    {
        var allowed = Path.GetFullPath(Path.Combine(root, "sessions")) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(directory).StartsWith(allowed, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Cleanup escaped own sessions root.");
        Directory.Delete(directory, recursive: true);
    }
    private static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException("FAIL: " + label);
        Checks.Add(label); Console.WriteLine("PASS: " + label);
    }

    private static void WriteReport(Options options)
    {
        Directory.CreateDirectory(options.Output);
        var summary = Samples.GroupBy(sample => new { sample.Fixture, sample.Implementation }).Select(group => new
        {
            group.Key.Fixture, group.Key.Implementation,
            WorkerExitMs = Summarize(group.Select(sample => sample.WorkerExitMs).ToArray()),
            PixelsReadyMs = Summarize(group.Select(sample => sample.PixelsReadyMs).ToArray()),
            CpuMs = Summarize(group.Select(sample => sample.TotalCpuMs).ToArray()),
            CpuCycles = Summarize(group.Select(sample => (double)sample.CpuCycles).ToArray()),
            ParentCpuMs = Summarize(group.Select(sample => sample.ParentCpuMs).ToArray()),
            JobPeakProcessMemoryBytes = Summarize(group.Select(sample => (double)sample.JobPeakProcessMemoryBytes).ToArray()),
            SampledPeakWorkingSetBytes = SummarizeAvailable(group.Where(sample => sample.SampledPeakWorkingSetBytes > 0)
                .Select(sample => (double)sample.SampledPeakWorkingSetBytes)),
            WorkingSetUnavailableSamples = group.Count(sample => sample.SampledPeakWorkingSetBytes == 0),
            WorkingSetPostExitAvailableSamples = group.Count(sample => sample.PostExitPeakAvailable)
        }).ToArray();
        var report = new
        {
            TimestampUtc = DateTime.UtcNow,
            Policy = "Fresh process per request; same production job: 25% system CPU, below normal, 1 GiB memory, one active process, start barrier; 20 second timeout. No application image cache.",
            Timing = "Stopwatch from before Process.Start to child exit / parent raw bitmap ready. Fixture generation, validation hashes and cleanup excluded. First run separated; no cold OS-cache claim.",
            Memory = "Primary: continuously tracked job PeakProcessMemoryUsed (peak private commit). Supplemental PSAPI native peak working-set counters sampled every 2ms and after exit; without PostExitPeakAvailable, working-set observation may be a lower bound.",
            Cpu = "GetProcessTimes user+kernel milliseconds for the whole child lifetime, plus QueryProcessCycleTime. Very short processes can have zero CPU ms due to Windows accounting granularity. AverageMachineCpuPercent normalizes by logical processor count.",
            Percentile = "Warm p95 uses nearest rank; with eight warm samples it equals their maximum. This is a bounded local experiment, not a population latency guarantee.",
            Environment = new { OS = RuntimeInformation.OSDescription, Runtime = RuntimeInformation.FrameworkDescription,
                Architecture = RuntimeInformation.ProcessArchitecture.ToString(), LogicalProcessors = System.Environment.ProcessorCount,
                Processor = System.Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"), Stopwatch.Frequency },
            RunsPerFixturePerWorker = options.Runs,
            Order = "AB/BA alternating pairs; starting order also alternates per fixture.",
            FirstPairStartsWith = options.RustFirst ? "rust" : "csharp",
            Implementations = new[] { Describe("csharp", options.Baseline), Describe("rust", options.Rust) },
            Checks, Errors, Summary = summary, Samples
        };
        File.WriteAllText(Path.Combine(options.Output, "comparison.json"), JsonSerializer.Serialize(report, JsonOptions), new UTF8Encoding(false));
        var markdown = new StringBuilder("# Image worker comparison\n\n");
        markdown.AppendLine("Same generated PNGs; fresh child each time; production resource limits. Times are milliseconds. Memory is MiB of continuously tracked peak job private commit.\n");
        markdown.AppendLine("| PNG | Worker | First ready | Warm ready p50 / p95 | Warm CPU mean | Warm peak commit p50 |\n|---|---|---:|---:|---:|---:|");
        foreach (var group in Samples.GroupBy(sample => new { sample.Fixture, sample.Implementation }))
        {
            var array = group.ToArray();
            var ready = Summarize(array.Select(sample => sample.PixelsReadyMs).ToArray());
            var cpu = Summarize(array.Select(sample => sample.TotalCpuMs).ToArray());
            var memory = Summarize(array.Select(sample => (double)sample.JobPeakProcessMemoryBytes).ToArray());
            markdown.AppendLine(FormattableString.Invariant($"| {group.Key.Fixture} | {group.Key.Implementation} | {ready.First:F2} | {ready.WarmP50:F2} / {ready.WarmP95:F2} | {cpu.WarmMean:F3} | {memory.WarmP50 / 1048576d:F2} |"));
        }
        markdown.AppendLine("\nPixels-ready is not a displayed WPF frame. No cold OS-cache guarantee. CPU accounting can quantize short processes; raw cycle counters and all observations are preserved in comparison.json. Supplemental working-set observations can be lower bounds when a child exits between polls.\n");
        markdown.AppendLine($"Checks: {Checks.Count}; timed samples: {Samples.Count}; errors: {Errors.Count}.\n");
        foreach (var error in Errors) markdown.AppendLine("Error: " + error);
        File.WriteAllText(Path.Combine(options.Output, "comparison.md"), markdown.ToString(), new UTF8Encoding(false));
    }

    private static Metric Summarize(double[] values)
    {
        var warm = values.Skip(1).OrderBy(value => value).ToArray();
        if (warm.Length == 0) warm = values;
        return new(values[0], Median(warm), warm[Math.Clamp((int)Math.Ceiling(warm.Length * .95) - 1, 0, warm.Length - 1)],
            warm.Min(), warm.Max(), warm.Average());
    }
    private static Metric? SummarizeAvailable(IEnumerable<double> values)
    {
        var available = values.ToArray();
        return available.Length == 0 ? null : Summarize(available);
    }
    private static double Median(double[] sorted) => sorted.Length % 2 == 0
        ? (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2 : sorted[sorted.Length / 2];
    private static object Describe(string name, string path)
    {
        var file = new FileInfo(path);
        return new { Name = name, FileName = file.Name, Bytes = file.Length, Sha256 = Fixtures.Hash(path), Version = FileVersionInfo.GetVersionInfo(path).ProductVersion };
    }

    private sealed record Worker(string Name, string Executable);
    private sealed record Metric(double First, double WarmP50, double WarmP95, double WarmMin, double WarmMax, double WarmMean);
    private sealed record Sample(string Implementation, string Fixture, int Iteration, bool FirstWorkerLaunch,
        int Width, int Height, long InputBytes, double WorkerExitMs, double PixelsReadyMs,
        double UserCpuMs, double KernelCpuMs, double TotalCpuMs, ulong CpuCycles, double ParentCpuMs,
        double AverageMachineCpuPercent, ulong SampledPeakWorkingSetBytes, ulong SampledPeakPrivateCommitBytes,
        ulong JobPeakProcessMemoryBytes, int MemoryObservationSamples, bool PostExitPeakAvailable, string TransportSha256);

    private sealed record Options(string Baseline, string Rust, string Output, int Runs, bool SkipGuards, bool RustFirst)
    {
        internal static Options Parse(string[] args)
        {
            string? baseline = null, rust = null, output = null;
            var runs = 9; var skip = false; var rustFirst = false;
            for (var index = 0; index < args.Length; index++)
            {
                if (args[index] == "--skip-guards") { skip = true; continue; }
                if (index + 1 >= args.Length) throw new ArgumentException("Missing value for " + args[index]);
                var value = args[++index];
                switch (args[index - 1])
                {
                    case "--baseline": baseline = Path.GetFullPath(value); break;
                    case "--rust": rust = Path.GetFullPath(value); break;
                    case "--out": output = Path.GetFullPath(value); break;
                    case "--runs": runs = Math.Clamp(int.Parse(value, CultureInfo.InvariantCulture), 2, 31); break;
                    case "--start-with": rustFirst = value switch
                    {
                        "rust" => true, "csharp" => false,
                        _ => throw new ArgumentException("--start-with must be csharp or rust.")
                    }; break;
                    default: throw new ArgumentException("Unknown argument: " + args[index - 1]);
                }
            }
            if (baseline is null || rust is null || !File.Exists(baseline) || !File.Exists(rust))
                throw new ArgumentException("Usage: --baseline CURRENT_QUICKPREVIEW_EXE --rust RUST_WORKER_EXE [--runs 9] [--out DIRECTORY]");
            output ??= Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../..", "artifacts", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)));
            return new(baseline, rust, output, runs, skip, rustFirst);
        }
    }
}
