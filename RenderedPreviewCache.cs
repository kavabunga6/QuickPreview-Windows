using System.IO;

namespace QuickPreview;

internal sealed record RenderedPreviewKey(string Kind, string Path, long Length, long ModifiedUtcTicks, long CreatedUtcTicks);

/// <summary>Recent decoded previews; no source handles or decoder processes are retained.</summary>
internal sealed class RenderedPreviewCache
{
    internal static readonly RenderedPreviewCache Shared = new(maximumEntries: 3);
    private static readonly TimeSpan MetadataBudget = TimeSpan.FromMilliseconds(100);
    private readonly object _sync = new();
    private readonly LinkedList<Entry> _recent = new();
    private readonly int _maximumEntries;
    private readonly long _maximumBytes;
    private long _bytes;

    internal RenderedPreviewCache(int maximumEntries = 2, long maximumBytes = 128L * 1024 * 1024)
    {
        if (maximumEntries < 1 || maximumBytes < 1) throw new ArgumentOutOfRangeException();
        _maximumEntries = maximumEntries;
        _maximumBytes = maximumBytes;
    }

    internal static async Task<RenderedPreviewKey?> CreateKeyAsync(string kind, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // A directory timestamp does not describe changes to thumbnail inputs.
        if (kind == "thumbnail") return null;
        try
        {
            var fullPath = System.IO.Path.GetFullPath(path);
            return await FolderPreviewService.RunBoundedAsync<RenderedPreviewKey?>(workerToken =>
            {
                workerToken.ThrowIfCancellationRequested();
                var info = new FileInfo(fullPath);
                info.Refresh();
                if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;
                var key = new RenderedPreviewKey(kind, fullPath, info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks);
                workerToken.ThrowIfCancellationRequested();
                return key;
            }, null, token, waitBudget: MetadataBudget, path: fullPath).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Metadata unavailable: render normally, but never trust a stale cached entry.
            return null;
        }
    }

    internal bool TryGet(RenderedPreviewKey key, out RenderedPreview? preview)
    {
        lock (_sync)
        {
            RemoveStaleVersions(key);
            for (var node = _recent.First; node is not null; node = node.Next)
            {
                if (node.Value.Key.Kind != key.Kind || !SamePath(node.Value.Key, key)) continue;
                preview = node.Value.Preview;
                _recent.Remove(node);
                _recent.AddFirst(node);
                return true;
            }
        }
        preview = null;
        return false;
    }

    // A scheduling hint only: the actual cache hit still requires a fresh file
    // stamp. Avoid delaying already decoded images for key-repeat coalescing.
    internal bool HasCandidate(string path)
    {
        var fullPath = System.IO.Path.GetFullPath(path);
        lock (_sync)
            return _recent.Any(entry => string.Equals(entry.Key.Path, fullPath, StringComparison.OrdinalIgnoreCase));
    }

    internal async Task StoreIfCurrentAsync(RenderedPreviewKey? key, RenderedPreview preview, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (key is null || !preview.Image.IsFrozen) return;
        long bytes;
        try
        {
            // WPF scanlines are DWORD-aligned, including indexed pixel formats.
            bytes = checked((((long)preview.Image.PixelWidth * preview.Image.Format.BitsPerPixel + 31) / 32) * 4 * preview.Image.PixelHeight);
        }
        catch (OverflowException) { return; }
        if (bytes <= 0 || bytes > _maximumBytes) return;

        var current = await CreateKeyAsync(key.Kind, key.Path, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (current is null) return;
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            RemoveStaleVersions(current);
            if (!SameVersion(key, current)) return;
            for (var node = _recent.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.Key.Kind == key.Kind && SamePath(node.Value.Key, key)) Remove(node);
                node = next;
            }
            while (_recent.Count >= _maximumEntries || _bytes > _maximumBytes - bytes)
                Remove(_recent.Last!);
            _recent.AddFirst(new Entry(key, preview, bytes));
            _bytes += bytes;
        }
    }

    internal long Bytes { get { lock (_sync) return _bytes; } }

    internal void Invalidate(string path)
    {
        lock (_sync)
        {
            for (var node = _recent.First; node is not null;)
            {
                var next = node.Next;
                if (string.Equals(node.Value.Key.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    _bytes -= node.Value.Bytes;
                    _recent.Remove(node);
                }
                node = next;
            }
        }
    }

    internal void TrimForHide(string? displayedPath)
    {
        lock (_sync)
        {
            // Foreground hits are promoted to the front. An unused prefetch
            // can be ahead of the displayed file, so discard that one first.
            if (_recent.Count > 1 && displayedPath is not null &&
                !string.Equals(_recent.First!.Value.Key.Path, displayedPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(_recent.First.Next!.Value.Key.Path, displayedPath, StringComparison.OrdinalIgnoreCase))
                Remove(_recent.First);
            while (_recent.Count > 2) Remove(_recent.Last!);
        }
    }

    internal void Clear()
    {
        lock (_sync) { _recent.Clear(); _bytes = 0; }
    }

    private void RemoveStaleVersions(RenderedPreviewKey current)
    {
        for (var node = _recent.First; node is not null;)
        {
            var next = node.Next;
            if (SamePath(node.Value.Key, current) && !SameVersion(node.Value.Key, current)) Remove(node);
            node = next;
        }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _bytes -= node.Value.Bytes;
        _recent.Remove(node);
    }

    private static bool SamePath(RenderedPreviewKey first, RenderedPreviewKey second) =>
        string.Equals(first.Path, second.Path, StringComparison.OrdinalIgnoreCase);
    private static bool SameVersion(RenderedPreviewKey first, RenderedPreviewKey second) =>
        first.Length == second.Length && first.ModifiedUtcTicks == second.ModifiedUtcTicks && first.CreatedUtcTicks == second.CreatedUtcTicks;
    private sealed record Entry(RenderedPreviewKey Key, RenderedPreview Preview, long Bytes);
}
