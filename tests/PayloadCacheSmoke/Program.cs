using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using QuickPreview;

internal static class Program
{
    private const BindingFlags Methods = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Type CacheType = typeof(App).Assembly.GetType("QuickPreview.NativePayloadCache", true)!;
    private static int _checks;

    [STAThread]
    private static int Main(string[] arguments)
    {
        try { RunAsync(arguments.Contains("--bridge")).GetAwaiter().GetResult(); return 0; }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static async Task RunAsync(bool bridge)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "payload-fixtures"));
        var directory = Path.GetFullPath(Path.Combine(root, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(directory);
        try
        {
            var paths = Enumerable.Range(0, 5).Select(index => Path.Combine(directory, $"generated-{index}.txt")).ToArray();
            foreach (var path in paths) File.WriteAllText(path, "original synthetic payload source");
            var before = paths.Select(Stamp).ToArray();
            var cache = New();
            var calls = 0;
            Task<byte[]?> Factory(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref calls);
                return Task.FromResult<byte[]?>(Document("Пример Ω 日本語 · <script>literal</script>", 987654321.125));
            }
            using (var first = await Load(cache, "office", paths[0], Factory))
            {
                Check(first is not null && calls == 1, "A first payload invokes its factory exactly once.");
                using var second = await Load(cache, "office", paths[0], Factory);
                Check(second is not null && !ReferenceEquals(first, second) && calls == 1,
                    "A cached payload returns its own independently disposable JsonDocument.");
                first!.Dispose();
                Check(second!.RootElement.GetProperty("Text").GetString() == "Пример Ω 日本語 · <script>literal</script>" &&
                      second.RootElement.GetProperty("Number").GetDecimal() == 987654321.125m,
                    "Disposing another consumer preserves cached Unicode, literal text and precise numeric values.");
            }
            using (var upper = await Load(cache, "office", paths[0].ToUpperInvariant(), Factory))
                Check(upper is not null && calls == 1, "Windows path casing reuses the same source version.");
            Check(Candidate(cache, paths[0].ToUpperInvariant()) && !Candidate(cache, paths[4]),
                "Only retained paths receive a case-insensitive cached-candidate scheduling hint.");

            var worker = typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker", true)!;
            var gate = (SemaphoreSlim)worker.GetProperty("WorkerGate", Methods)!.GetValue(null)!;
            await gate.WaitAsync();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                async Task<byte[]?> Blocked(CancellationToken token)
                {
                    await gate.WaitAsync(token);
                    try { throw new InvalidOperationException("A cached payload must never enter the decoder factory."); }
                    finally { gate.Release(); }
                }
                using var ready = await Load(cache, "office", paths[0], Blocked, timeout.Token);
                Check(ready is not null, "A cache hit completes while the production decoder gate is occupied.");
            }
            finally { gate.Release(); }

            using (var exclusive = new FileStream(paths[0], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(exclusive.Length > 0, "Cached data retains no open source-file handle.");
            Check(paths.Select(Stamp).SequenceEqual(before), "Ordinary cache operations leave fixture bytes and file versions unchanged.");

            var kinds = new[] { "archive", "office", "document", "spreadsheet", "text", "source", "table", "technical" };
            cache = New(); calls = 0;
            foreach (var kind in kinds)
            {
                using var first = await Load(cache, kind, paths[0], Factory);
                using var repeat = await Load(cache, kind, paths[0], Factory);
            }
            Check(calls == kinds.Length, "All eight standalone-source payload kinds are cached with distinct handler keys.");
            Check(Count(cache) == 8 && Bytes(cache) <= 16L * 1024 * 1024, "The default entry and UTF-8 byte budgets are enforced.");
            foreach (var kind in new[] { "model", "pdf", "image", "native-image", "unknown" })
            {
                var previous = calls;
                using var first = await Load(cache, kind, paths[0], Factory);
                using var repeat = await Load(cache, kind, paths[0], Factory);
                Check(calls == previous + 2, $"{kind} bypasses the standalone-source cache.");
            }

            cache = New(2, 1024); calls = 0;
            using (await Load(cache, "text", paths[0], Factory)) { }
            using (await Load(cache, "text", paths[1], Factory)) { }
            using (await Load(cache, "text", paths[0], Factory)) { }
            using (await Load(cache, "text", paths[2], Factory)) { }
            var populatedCalls = calls;
            using (await Load(cache, "text", paths[0], Factory)) { }
            Check(calls == populatedCalls, "An LRU hit preserves the recently viewed result.");
            using (await Load(cache, "text", paths[1], Factory)) { }
            Check(calls == populatedCalls + 1 && Count(cache) == 2, "Inserting another source evicts only the least recently used entry.");

            var one = JsonSerializer.SerializeToUtf8Bytes(new { Text = new string('x', 90) }).Length;
            cache = New(8, one + 3); calls = 0;
            Task<byte[]?> BudgetFactory(CancellationToken _) { calls++; return Task.FromResult<byte[]?>(Document(new string('x', 90))); }
            using (await Load(cache, "text", paths[0], BudgetFactory)) { }
            using (await Load(cache, "text", paths[1], BudgetFactory)) { }
            Check(Count(cache) == 1 && Bytes(cache) <= one + 3, "The byte budget can evict data before the entry limit is reached.");
            Task<byte[]?> Oversize(CancellationToken _) => Task.FromResult<byte[]?>(Document(new string('y', 1000)));
            using (var large = await Load(cache, "text", paths[2], Oversize))
                Check(large?.RootElement.GetProperty("Text").GetString()?.Length == 1000, "An uncacheable large successful result still reaches its caller.");
            Check(Count(cache) == 1 && Bytes(cache) <= one + 3, "An oversized result neither exceeds the budget nor evicts a useful entry.");

            cache = New(); calls = 0;
            using (await Load(cache, "office", paths[0], Factory)) { }
            var previousModified = File.GetLastWriteTimeUtc(paths[0]);
            File.SetLastWriteTimeUtc(paths[0], previousModified.AddSeconds(5));
            using (await Load(cache, "office", paths[0], Factory)) { }
            Check(calls == 2, "A changed timestamp invalidates a same-length cached document.");
            File.AppendAllText(paths[0], "+changed");
            using (await Load(cache, "office", paths[0], Factory)) { }
            Check(calls == 3, "A changed source length invalidates the cached document.");
            File.SetCreationTimeUtc(paths[0], File.GetCreationTimeUtc(paths[0]).AddSeconds(10));
            using (await Load(cache, "office", paths[0], Factory)) { }
            Check(calls == 4, "A changed creation version invalidates a replaced same-path source.");

            cache = New(); calls = 0;
            Task<byte[]?> ChangedDuringRead(CancellationToken _)
            {
                calls++;
                File.SetLastWriteTimeUtc(paths[1], File.GetLastWriteTimeUtc(paths[1]).AddSeconds(5));
                return Task.FromResult<byte[]?>(Document("generated during source modification"));
            }
            using (await Load(cache, "archive", paths[1], ChangedDuringRead)) { }
            Check(Count(cache) == 0, "A source changed during parsing is not retained under its old stamp.");
            using (await Load(cache, "archive", paths[1], Factory)) { }
            Check(calls == 2 && Count(cache) == 1, "The current source version can be parsed and cached normally afterward.");

            cache = New(); calls = 0;
            Task<byte[]?> Unsupported(CancellationToken _) { calls++; return Task.FromResult<byte[]?>(null); }
            Check(await Load(cache, "office", paths[2], Unsupported) is null &&
                  await Load(cache, "office", paths[2], Unsupported) is null && calls == 2,
                "Unsupported results are never cached and preserve fallback semantics.");
            await ExpectFailure<InvalidDataException>(() => Load(cache, "office", paths[2], _ =>
                throw new InvalidDataException("generated reader failure")));
            Check(Count(cache) == 0, "Failed reader results leave no cache entry.");
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                await ExpectFailure<OperationCanceledException>(() => Load(cache, "office", paths[2], Factory, canceled.Token));
                Check(calls == 2, "An already-canceled request never enters its factory.");
            }
            using (var canceled = new CancellationTokenSource())
            {
                await ExpectFailure<OperationCanceledException>(() => Load(cache, "office", paths[2], _ =>
                {
                    var unreturned = Document("canceled result"); canceled.Cancel(); return Task.FromResult<byte[]?>(unreturned);
                }, canceled.Token));
                Check(Count(cache) == 0, "Cancellation after factory completion cannot parse, return or publish canceled data.");
            }

            cache = New();
            using (await Load(cache, "text", paths[3], Factory)) { }
            var all = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Load(cache, "text", paths[3], Factory)));
            Check(all.All(document => document?.RootElement.GetProperty("Text").GetString()?.StartsWith("Пример", StringComparison.Ordinal) == true),
                "Concurrent cache consumers receive valid independent payloads.");
            foreach (var document in all) document?.Dispose();
            using (var final = await Load(cache, "text", paths[3], Factory))
                Check(final is not null, "Disposing all concurrent consumers preserves the retained immutable bytes.");
            Clear(cache);
            Check(Count(cache) == 0 && Bytes(cache) == 0, "Clearing the cache releases all retained entries and byte accounting.");
            Check(!Candidate(cache, paths[3]), "Clearing also removes cached-candidate scheduling hints.");
            if (bridge) await CheckBridgeAsync(paths[4]);
            Console.WriteLine($"PASS: {_checks} payload cache checks.");
        }
        finally
        {
            if (!directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unsafe fixture cleanup target.");
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task CheckBridgeAsync(string path)
    {
        var executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "../../../../../native/image-worker-rust/target/release/quickpreview-image-worker.exe"));
        if (!File.Exists(executable)) throw new FileNotFoundException("Build the native worker before bridge checks.", executable);
        var previousBackend = Environment.GetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER");
        var backend = typeof(App).Assembly.GetType("QuickPreview.RustPreviewBackend", true)!;
        var shared = CacheType.GetField("Shared", Methods)!.GetValue(null)!;
        var worker = typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker", true)!;
        var gate = (SemaphoreSlim)worker.GetProperty("WorkerGate", Methods)!.GetValue(null)!;
        Task<JsonDocument?> Read(CancellationToken token = default) =>
            (Task<JsonDocument?>)backend.GetMethod("TryPayloadAsync", Methods)!.Invoke(null, new object[] { "text", path, token })!;
        Clear(shared);
        try
        {
            Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", executable);
            using (var first = await Read())
                Check(first?.RootElement.GetProperty("Text").GetString() == File.ReadAllText(path),
                    "The actual native text bridge returns the generated source content.");
            await gate.WaitAsync();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                using var hit = await Read(timeout.Token);
                Check(hit?.RootElement.GetProperty("Text").GetString() == File.ReadAllText(path),
                    "The actual native bridge reuses its payload while the worker gate is occupied.");
            }
            finally { gate.Release(); }
            Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", "off");
            Check(await Read() is null, "Disabling the native backend preserves fallback despite a cached native payload.");
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                await ExpectFailure<OperationCanceledException>(() => Read(canceled.Token));
                Check(true, "Disabling the backend does not suppress cancellation of a native payload request.");
            }
            Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", executable);
            File.WriteAllText(path, "changed synthetic bridge source");
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(5));
            using var changed = await Read();
            Check(changed?.RootElement.GetProperty("Text").GetString() == "changed synthetic bridge source",
                "The actual bridge replaces cached content after a source change.");
            using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            Check(exclusive.Length > 0, "The actual cached bridge leaves no source or worker handle behind.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", previousBackend);
            Clear(shared);
        }
    }

    private static object New(int entries = 8, long bytes = 16L * 1024 * 1024) =>
        Activator.CreateInstance(CacheType, Methods, null, new object[] { entries, bytes }, null)!;
    private static Task<JsonDocument?> Load(object cache, string kind, string path,
        Func<CancellationToken, Task<byte[]?>> factory, CancellationToken token = default) =>
        (Task<JsonDocument?>)CacheType.GetMethod("GetOrCreateBytesAsync", Methods)!.Invoke(cache, new object[] { kind, path, factory, token })!;
    private static long Bytes(object cache) => (long)CacheType.GetField("_bytes", Methods)!.GetValue(cache)!;
    private static int Count(object cache)
    {
        var entries = CacheType.GetField("_recent", Methods)!.GetValue(cache)!;
        return (int)entries.GetType().GetProperty("Count")!.GetValue(entries)!;
    }
    private static void Clear(object cache) => CacheType.GetMethod("Clear", Methods)!.Invoke(cache, null);
    private static bool Candidate(object cache, string path) =>
        (bool)CacheType.GetMethod("HasCandidate", Methods)!.Invoke(cache, new object[] { path })!;
    private static byte[] Document(string text, double? number = null) => number is { } value
        ? JsonSerializer.SerializeToUtf8Bytes(new { Text = text, Number = value })
        : JsonSerializer.SerializeToUtf8Bytes(new { Text = text });
    private static string Stamp(string path) =>
        $"{new FileInfo(path).Length}:{File.GetLastWriteTimeUtc(path).Ticks}:{File.GetCreationTimeUtc(path).Ticks}:{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))}";
    private static async Task ExpectFailure<T>(Func<Task<JsonDocument?>> action) where T : Exception
    {
        try { using var unexpected = await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException("FAIL: " + message);
        _checks++; Console.WriteLine("PASS: " + message);
    }
}
