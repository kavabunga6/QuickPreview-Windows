using System.IO;

namespace QuickPreview;

/// <summary>A private directory per decode. Cleanup never follows links or recurses into unknown content.</summary>
internal sealed class WorkerWorkspace : IDisposable
{
    private static readonly string[] Roots = { "renders", "rust-renders" };
    private const string LeaseName = ".active";
    private static int _cleanupFailures;
    private readonly string _root;
    private readonly FileStream _lease;

    internal string Location { get; }
    internal static int CleanupFailures => Volatile.Read(ref _cleanupFailures);

    internal WorkerWorkspace(bool rust)
    {
        _root = Root(rust ? Roots[1] : Roots[0]);
        Location = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        var parent = Path.GetDirectoryName(_root)!;
        Directory.CreateDirectory(parent);
        EnsurePlainDirectory(parent);
        Directory.CreateDirectory(_root);
        EnsurePlainDirectory(_root);
        Directory.CreateDirectory(Location);
        EnsurePlainDirectory(Location);
        _lease = new FileStream(Path.Combine(Location, LeaseName), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None);
    }

    private static string Root(string name) =>
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), "QuickPreview", name));

    private static void EnsurePlainDirectory(string path)
    {
        const FileAttributes mask = FileAttributes.Directory | FileAttributes.ReparsePoint;
        if ((File.GetAttributes(path) & mask) != FileAttributes.Directory)
            throw new IOException("Недоступен временный каталог предпросмотра.");
    }

    public void Dispose()
    {
        try { _lease.Dispose(); }
        finally
        {
            // The common case is synchronous. Temporary antivirus locks should
            // not block the next decoder or keep the foreground gate occupied.
            _ = RemoveWithRetriesAsync(_root, Location);
        }
    }

    internal static void StartCleanup() => _ = Task.Run(SweepAsync);

    internal static async Task SweepAsync()
    {
        var cutoff = DateTime.UtcNow.AddDays(-1);
        foreach (var name in Roots)
        {
            try
            {
                var root = Root(name);
                foreach (var session in Sessions(root))
                {
                    if (session.LastWriteTimeUtc >= cutoff) continue;
                    await RemoveWithRetriesAsync(root, session.FullName, sweep: true).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { Interlocked.Increment(ref _cleanupFailures); }
        }
    }

    internal static long GetTemporaryBytes()
    {
        long size = 0;
        foreach (var name in Roots)
        {
            try
            {
                foreach (var session in Sessions(Root(name)))
                {
                    try
                    {
                        foreach (var file in SessionFiles(session).Take(128)) size += file.Length;
                    }
                    catch (Exception ex) when (IsFileError(ex)) { }
                }
            }
            catch (Exception ex) when (IsFileError(ex)) { }
        }
        return size;
    }

    private static IEnumerable<DirectoryInfo> Sessions(string root)
    {
        if (!Directory.Exists(root)) yield break;
        EnsurePlainDirectory(Path.GetDirectoryName(root)!);
        EnsurePlainDirectory(root);
        foreach (var child in new DirectoryInfo(root).EnumerateDirectories())
            if (Guid.TryParseExact(child.Name, "N", out _) && (child.Attributes & FileAttributes.ReparsePoint) == 0)
                yield return child;
    }

    private static IEnumerable<FileInfo> SessionFiles(DirectoryInfo directory)
    {
        foreach (var item in directory.EnumerateFileSystemInfos())
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw UnsafeContents();
            if (item is FileInfo file && item.Name is (LeaseName or "preview.png" or "preview.bgra" or
                "result.json" or "payload.json" or "request.json"))
                yield return file;
            else if (item is DirectoryInfo config && item.Name == "decoder-config")
            {
                foreach (var entry in config.EnumerateFileSystemInfos())
                {
                    if (entry is not FileInfo xml || (entry.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        !entry.Extension.Equals(".xml", StringComparison.OrdinalIgnoreCase)) throw UnsafeContents();
                    yield return xml;
                }
            }
            else throw UnsafeContents();
        }
    }

    private static InvalidDataException UnsafeContents() => new("Неизвестное содержимое временного каталога.");

    private static async Task RemoveWithRetriesAsync(string root, string path, bool sweep = false)
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!Guid.TryParseExact(Path.GetFileName(path), "N", out _) ||
                    !string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)), root, StringComparison.OrdinalIgnoreCase)) return;
                EnsurePlainDirectory(Path.GetDirectoryName(root)!);
                EnsurePlainDirectory(root);
                EnsurePlainDirectory(path);
                // Validate the entire small manifest before deleting even one
                // output. A locked lease belongs to a still-running instance.
                var files = SessionFiles(new DirectoryInfo(path)).Take(128).ToArray();
                if (files.Length >= 128) throw UnsafeContents();
                var lease = files.FirstOrDefault(x => x.Name == LeaseName);
                FileStream? ownership;
                try { ownership = lease?.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException ex) when (sweep && (ex.HResult & 0xFFFF) == 32)
                { return; } // A locked lease belongs to a running instance.
                using (ownership)
                {
                    foreach (var file in files)
                        if (file != lease) file.Delete();
                    var config = Path.Combine(path, "decoder-config");
                    if (Directory.Exists(config))
                    {
                        EnsurePlainDirectory(config);
                        Directory.Delete(config);
                    }
                }
                lease?.Delete();
                Directory.Delete(path);
                return;
            }
            catch (InvalidDataException) { break; }
            catch (DirectoryNotFoundException) { return; }
            catch (FileNotFoundException) { if (!Directory.Exists(path)) return; }
            catch (Exception ex) when (IsFileError(ex)) { }
            if (attempt < 3) await Task.Delay(50 << attempt).ConfigureAwait(false);
        }
        Interlocked.Increment(ref _cleanupFailures);
    }

    private static bool IsFileError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Security.SecurityException;
}
