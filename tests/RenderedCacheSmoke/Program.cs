using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QuickPreview;

internal static class Program
{
    private static readonly Type CacheType = typeof(App).Assembly.GetType("QuickPreview.RenderedPreviewCache", true)!;
    private static readonly Type PreviewType = typeof(App).Assembly.GetType("QuickPreview.RenderedPreview", true)!;
    private const BindingFlags Methods = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static int _checks;

    [STAThread] private static int Main()
    {
        try { RunAsync().GetAwaiter().GetResult(); return 0; }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static async Task RunAsync()
    {
        var fixtureRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "cache-fixtures"));
        var directory = Path.GetFullPath(Path.Combine(fixtureRoot, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(directory);
        try
        {
            var paths = Enumerable.Range(0, 4).Select(index => Path.Combine(directory, $"original-{index}.png")).ToArray();
            foreach (var path in paths) File.WriteAllText(path, "original synthetic fixture");
            var keys = new object[paths.Length];
            for (var index = 0; index < paths.Length; index++) keys[index] = (await KeyAsync("native-image", paths[index]))!;
            var cache = NewCache();
            var a = Preview(2, 2);
            var b = Preview(2, 2);
            var c = Preview(2, 2);
            Check(!TryGet(cache, keys[0], out _), "First request is a cache miss.");
            await StoreAsync(cache, keys[0], a);
            await StoreAsync(cache, keys[1], b);
            Check(TryGet(cache, keys[0], out var hitA) && ReferenceEquals(hitA, a), "Returning to the first of two images reuses the same decoded preview.");
            var upperCase = await KeyAsync("native-image", paths[0].ToUpperInvariant());
            Check(upperCase is not null && TryGet(cache, upperCase, out hitA) && ReferenceEquals(hitA, a), "Windows path casing does not create a duplicate cache entry.");
            await StoreAsync(cache, keys[2], c);
            Check(!TryGet(cache, keys[1], out _), "Third image evicts the least recently viewed image.");
            Check(TryGet(cache, keys[0], out _) && TryGet(cache, keys[2], out _), "Two most recently viewed images remain available.");
            using (var exclusive = new FileStream(paths[0], FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(exclusive.Length > 0, "Cached preview keeps no source-file handle open.");

            var originalModified = File.GetLastWriteTimeUtc(paths[0]);
            File.SetLastWriteTimeUtc(paths[0], originalModified.AddSeconds(5));
            var modified = (await KeyAsync("native-image", paths[0]))!;
            Check(!TryGet(cache, modified, out _) && !TryGet(cache, keys[0], out _), "A changed modification timestamp invalidates old pixels even when length is unchanged.");
            await StoreAsync(cache, modified, a);
            File.AppendAllText(paths[0], "+changed");
            var resized = (await KeyAsync("native-image", paths[0]))!;
            Check(!TryGet(cache, resized, out _), "Changed source length invalidates the preview.");
            await StoreAsync(cache, modified, b);
            Check(!TryGet(cache, resized, out _), "A file changed during decoding is not cached under the old version.");

            await StoreAsync(cache, resized, a);
            var modifiedBeforeReplace = File.GetLastWriteTimeUtc(paths[0]);
            var createdBeforeReplace = File.GetCreationTimeUtc(paths[0]);
            var contentBeforeReplace = File.ReadAllText(paths[0]);
            File.Delete(paths[0]);
            File.WriteAllText(paths[0], contentBeforeReplace);
            File.SetLastWriteTimeUtc(paths[0], modifiedBeforeReplace);
            File.SetCreationTimeUtc(paths[0], createdBeforeReplace.AddSeconds(10));
            var replaced = (await KeyAsync("native-image", paths[0]))!;
            Check(!TryGet(cache, replaced, out _), "Replacing a same-sized file with preserved modification time still invalidates its creation version.");

            Check(await KeyAsync("thumbnail", directory) is null, "Directory thumbnail inputs are not cached by an insufficient directory stamp.");
            Check(await KeyAsync("native-image", Path.Combine(directory, "missing.png")) is null, "Missing files cannot reuse stale pixels.");
            Check(await KeyAsync("native-image", directory) is null, "A directory does not create an image cache key.");
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                await ExpectCanceledAsync(() => KeyAsync("native-image", paths[0], canceled.Token), "Already-canceled cache lookup is rejected.");
                await ExpectCanceledAsync(() => StoreAsync(cache, replaced, b, canceled.Token), "Already-canceled decode is not stored.");
            }
            Check(!TryGet(cache, replaced, out _), "Canceled store leaves no reusable preview.");

            var budget = NewCache(maximumBytes: 20);
            await StoreAsync(budget, keys[1], a);
            await StoreAsync(budget, keys[2], b);
            Check(!TryGet(budget, keys[1], out _) && TryGet(budget, keys[2], out _), "Pixel-byte budget evicts an image even before reaching the entry limit.");
            await StoreAsync(budget, keys[3], Preview(3, 3));
            Check(!TryGet(budget, keys[3], out _) && TryGet(budget, keys[2], out _), "A single oversize preview is skipped without displacing a useful image.");
            var mutable = Activator.CreateInstance(PreviewType, new WriteableBitmap(1, 1, 96, 96, PixelFormats.Bgra32, null), "mutable")!;
            await StoreAsync(cache, replaced, mutable);
            Check(!TryGet(cache, replaced, out _), "Unfrozen mutable bitmaps are never retained across threads.");

            Clear(cache);
            var current = new object[paths.Length];
            for (var index = 0; index < paths.Length; index++) current[index] = (await KeyAsync("native-image", paths[index]))!;
            var visible = NewCache(maximumEntries: 3);
            for (var i = 0; i < 3; i++) await StoreAsync(visible, current[i], a);
            CacheType.GetMethod("TrimForHide", Methods)!.Invoke(visible, new object?[] { paths[1] });
            Check(TryGet(visible, current[0], out _) && TryGet(visible, current[1], out _) && !TryGet(visible, current[2], out _),
                "Hide drops speculation before the two displayed images.");
            await Task.WhenAll(Enumerable.Range(0, 24).Select(async index =>
            {
                await StoreAsync(cache, current[index % current.Length], a);
                _ = TryGet(cache, current[(index + 1) % current.Length], out _);
            }));
            Check(current.Count(key => TryGet(cache, key, out _)) <= 2, "Concurrent stores and hits preserve the two-entry limit.");
            Clear(cache);
            Check(current.All(key => !TryGet(cache, key, out _)), "Clearing the cache releases all retained entries.");
            Check(paths.All(path => File.ReadAllText(path).StartsWith("original synthetic fixture", StringComparison.Ordinal)), "Cache checks do not modify input content.");
            Console.WriteLine($"PASS Rendered cache: {_checks} checks; no UI windows, hooks or installed processes used.");
        }
        finally
        {
            if (directory.StartsWith(fixtureRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static object NewCache(int maximumEntries = 2, long maximumBytes = 128L * 1024 * 1024) =>
        Activator.CreateInstance(CacheType, Methods, binder: null, args: new object[] { maximumEntries, maximumBytes }, culture: null)!;
    private static async Task<object?> KeyAsync(string kind, string path, CancellationToken token = default)
    {
        var task = (Task)CacheType.GetMethod("CreateKeyAsync", Methods)!.Invoke(null, new object[] { kind, path, token })!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task);
    }
    private static bool TryGet(object cache, object key, out object? value)
    {
        var arguments = new object?[] { key, null };
        var hit = (bool)CacheType.GetMethod("TryGet", Methods)!.Invoke(cache, arguments)!;
        value = arguments[1];
        return hit;
    }
    private static Task StoreAsync(object cache, object key, object preview, CancellationToken token = default) =>
        (Task)CacheType.GetMethod("StoreIfCurrentAsync", Methods)!.Invoke(cache, new[] { key, preview, token })!;
    private static void Clear(object cache) => CacheType.GetMethod("Clear", Methods)!.Invoke(cache, null);
    private static object Preview(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)127);
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return Activator.CreateInstance(PreviewType, bitmap, "original synthetic pixels")!;
    }
    private static async Task ExpectCanceledAsync(Func<Task> action, string label)
    {
        try { await action(); throw new InvalidOperationException("FAIL: " + label); }
        catch (OperationCanceledException) { Check(true, label); }
    }
    private static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException("FAIL: " + label);
        _checks++;
        Console.WriteLine("PASS: " + label);
    }
}
