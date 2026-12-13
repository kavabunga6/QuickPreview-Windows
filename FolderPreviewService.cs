using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace QuickPreview;

internal sealed record FolderPreviewEntry(string Name, bool IsDirectory, long? Size);
internal sealed record FolderListing(IReadOnlyList<FolderPreviewEntry> Entries, bool IsTruncated, string? Error = null);
internal sealed record PreviewPathInfo(bool Exists, bool IsDirectory, long Length, DateTime LastWriteTime);

/// <summary>Bounded readers separated by operation and path type. A blocked SMB MoveNext cannot accumulate abandoned workers.</summary>
internal static class FolderPreviewService
{
    private const int MaximumEntries = 4096;
    private static readonly TimeSpan ScanBudget = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(2);
    private static readonly SemaphoreSlim Local = new(1, 1);
    private static readonly SemaphoreSlim Remote = new(1, 1);
    private static readonly SemaphoreSlim DirectoryScan = new(1, 1);
    private static readonly SemaphoreSlim LocalProbe = new(1, 1);
    private static readonly SemaphoreSlim RemoteProbe = new(1, 1);
    private static readonly SemaphoreSlim LocalModel = new(2, 2);
    private static readonly SemaphoreSlim RemoteModel = new(1, 1);

    // Check the DOS drive mapping without asking a potentially offline device
    // for a volume label, free space, attributes, or a connection.
    internal static bool IsLocalPath(string path)
    {
        if (path.Length < 3 || !char.IsLetter(path[0]) || path[1] != ':' || path[2] is not ('\\' or '/')) return false;
        var mapping = new System.Text.StringBuilder(512);
        return QueryDosDevice(path[..2], mapping, mapping.Capacity) != 0 &&
            mapping.ToString().StartsWith(@"\Device\HarddiskVolume", StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint QueryDosDevice(string name, System.Text.StringBuilder path, int length);

    internal static Task<FolderListing> LoadAsync(string path, CancellationToken token) =>
        RunBoundedAsync(workerToken => ReadFolder(path, workerToken),
            new FolderListing(Array.Empty<FolderPreviewEntry>(), true, "Содержимое папки временно недоступно. Откройте её в Проводнике."), token, path: path, directory: true);

    internal static Task<PreviewPathInfo?> ReadPathInfoAsync(string path, CancellationToken token) =>
        RunBoundedAsync<PreviewPathInfo?>(workerToken =>
        {
            workerToken.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                var attributes = info.Attributes;
                if (attributes == (FileAttributes)(-1)) return new(false, false, 0, DateTime.MinValue);
                var directory = (attributes & FileAttributes.Directory) != 0;
                var length = directory ? 0 : info.Length;
                var modified = info.LastWriteTime;
                workerToken.ThrowIfCancellationRequested();
                return new(true, directory, length, modified);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            { return new(false, false, 0, DateTime.MinValue); }
        }, null, token, path: path);

    internal static async Task<IReadOnlyList<string>> NavigationAsync(string path, CancellationToken token)
    {
        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(parent)) return new[] { path };
        return await RunBoundedAsync(workerToken => ReadNavigation(parent, path, workerToken), (IReadOnlyList<string>)new[] { path }, token, path: path, directory: true);
    }

    internal static async Task<T> RunBoundedAsync<T>(Func<CancellationToken, T> action, T unavailable,
        CancellationToken token, TimeSpan? waitBudget = null, string? path = null, bool auxiliary = false,
        bool directory = false, bool model = false)
    {
        token.ThrowIfCancellationRequested();
        var local = path is null || IsLocalPath(path);
        var gate = auxiliary ? (local ? LocalProbe : RemoteProbe) :
            model ? (local ? LocalModel : RemoteModel) :
            !local ? Remote : directory ? DirectoryScan : Local;
        var timeout = waitBudget ?? WaitBudget;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        cancellation.CancelAfter(timeout);
        var workerToken = cancellation.Token;
        try
        {
            await gate.WaitAsync(workerToken).ConfigureAwait(false);
            Task<T> task;
            try { task = Task.Run(() => action(workerToken), CancellationToken.None); }
            catch { gate.Release(); throw; }
            // Only the actual system call returning can release its slot.
            _ = task.ContinueWith(completed =>
            {
                _ = completed.Exception;
                gate.Release();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return await task.WaitAsync(workerToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && workerToken.IsCancellationRequested)
        { return unavailable; }
    }

    private static FolderListing ReadFolder(string path, CancellationToken token)
    {
        var entries = new List<FolderPreviewEntry>();
        var watch = Stopwatch.StartNew();
        var truncated = false;
        string? error = null;
        try
        {
            // Read only top-level filesystem metadata. Never resolve shell links,
            // load icons/preview handlers, open file contents or recurse into children.
            using var iterator = new DirectoryInfo(path).EnumerateFileSystemInfos().GetEnumerator();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (watch.Elapsed >= ScanBudget) { truncated = true; break; }
                if (!iterator.MoveNext()) break;
                token.ThrowIfCancellationRequested();
                if (entries.Count >= MaximumEntries) { truncated = true; break; }
                var entry = iterator.Current;
                long? length = null;
                if (entry is FileInfo file)
                    try
                    {
                        // The enumerated attributes belong to this entry. Asking
                        // Length for a link/placeholder could consult its target.
                        if ((file.Attributes & FileAttributes.ReparsePoint) == 0)
                            length = file.Length;
                    }
                    catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
                entries.Add(new(entry.Name, entry is DirectoryInfo, length));
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            truncated = true;
            error = entries.Count == 0
                ? "Содержимое папки временно недоступно. Откройте её в Проводнике."
                : "Часть содержимого папки недоступна.";
        }
        var sorted = entries.OrderByDescending(entry => entry.IsDirectory)
            .ThenBy(entry => entry.Name, NaturalComparer.Instance).ToArray();
        token.ThrowIfCancellationRequested();
        return new(sorted, truncated, error);
    }

    private static IReadOnlyList<string> ReadNavigation(string parent, string current, CancellationToken token)
    {
        var paths = new List<string>();
        var watch = Stopwatch.StartNew();
        try
        {
            using var iterator = Directory.EnumerateFiles(parent).GetEnumerator();
            while (paths.Count < MaximumEntries && watch.Elapsed < ScanBudget)
            {
                token.ThrowIfCancellationRequested();
                if (!iterator.MoveNext()) break;
                paths.Add(iterator.Current);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        token.ThrowIfCancellationRequested();
        if (!paths.Contains(current, StringComparer.OrdinalIgnoreCase))
        {
            if (paths.Count >= MaximumEntries) paths.RemoveAt(paths.Count - 1);
            paths.Add(current);
        }
        return paths.OrderBy(candidate => Path.GetFileName(candidate) ?? string.Empty, NaturalComparer.Instance).ToArray();
    }

    private sealed class NaturalComparer : IComparer<string>
    {
        internal static readonly NaturalComparer Instance = new();
        public int Compare(string? first, string? second) => StrCmpLogicalW(first ?? "", second ?? "");
    }
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int StrCmpLogicalW(string first, string second);
}
