using System.IO;
using System.Text.Json;

namespace QuickPreview;

/// <summary>Bounded parsed-file results, retained as immutable UTF-8 rather than disposable documents.</summary>
internal sealed class NativePayloadCache
{
    internal static readonly NativePayloadCache Shared = new();
    private const int MaximumPayloadBytes = 16 * 1024 * 1024;
    private readonly object _sync = new();
    private readonly LinkedList<Entry> _recent = new();
    private readonly int _maximumEntries;
    private readonly long _maximumBytes;
    private long _bytes;

    internal NativePayloadCache(int maximumEntries = 8, long maximumBytes = 16L * 1024 * 1024)
    {
        if (maximumEntries < 1 || maximumBytes < 1) throw new ArgumentOutOfRangeException();
        _maximumEntries = maximumEntries;
        _maximumBytes = maximumBytes;
    }

    // The factory transfers its fresh byte array to this cache and must not
    // modify or reuse it. Returned documents have independent ownership and
    // expose those bytes read-only; disposing one cannot invalidate another.
    internal async Task<JsonDocument?> GetOrCreateBytesAsync(string kind, string path,
        Func<CancellationToken, Task<byte[]?>> factory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Model results also depend on companion files. PDF and images have
        // their own caches; do not trust a single source stamp for those kinds.
        var key = Supports(kind)
            ? await RenderedPreviewCache.CreateKeyAsync("payload:" + kind, path, token).ConfigureAwait(false)
            : null;
        token.ThrowIfCancellationRequested();
        var bytes = key is null ? null : TryGet(key);
        if (bytes is not null && key is not null)
        {
            var cached = await Task.Run(() => Parse(bytes, token), token).ConfigureAwait(false);
            try
            {
                // A source can change while a large cached document is parsed.
                var current = await RenderedPreviewCache.CreateKeyAsync(key.Kind, path, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (current is not null && SameVersion(key, current)) return cached;
                if (current is not null) RemoveStaleVersions(current);
                key = current;
            }
            catch { cached.Dispose(); throw; }
            cached.Dispose();
        }

        var data = await factory(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (data is null) return null;
        if (data.Length > MaximumPayloadBytes)
            throw new InvalidDataException("Rust-модуль не вернул допустимые данные предпросмотра.");
        // Parsing stays off the input/UI dispatcher, including cache hits and
        // factories which complete synchronously. A miss is parsed only once.
        var result = await Task.Run(() => Parse(data, token), token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (key is null || data.Length > _maximumBytes) return result;
            var current = await RenderedPreviewCache.CreateKeyAsync(key.Kind, path, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (current is not null) StoreIfCurrent(key, current, data, token);
            return result;
        }
        catch
        {
            // The caller has not received document ownership if cancellation
            // or a metadata operation fails after parsing completed.
            result.Dispose();
            throw;
        }
    }

    // Scheduling hint only. Actual hits always require freshly read source stamps.
    internal bool HasCandidate(string path)
    {
        var fullPath = Path.GetFullPath(path);
        lock (_sync)
            return _recent.Any(entry => string.Equals(entry.Key.Path, fullPath, StringComparison.OrdinalIgnoreCase));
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
                    Remove(node);
                }
                node = next;
            }
        }
    }

    internal void Clear()
    {
        lock (_sync) { _recent.Clear(); _bytes = 0; }
    }

    private static bool Supports(string kind) => kind is
        "archive" or "office" or "document" or "spreadsheet" or "text" or "source" or "table" or "technical";

    private byte[]? TryGet(RenderedPreviewKey key)
    {
        lock (_sync)
        {
            RemoveStaleVersionsCore(key);
            for (var node = _recent.First; node is not null; node = node.Next)
            {
                if (node.Value.Key.Kind != key.Kind || !SamePath(node.Value.Key, key)) continue;
                var data = node.Value.Data;
                _recent.Remove(node);
                _recent.AddFirst(node);
                return data;
            }
            return null;
        }
    }

    private static JsonDocument Parse(byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var document = JsonDocument.Parse(bytes.AsMemory(), new JsonDocumentOptions { MaxDepth = 64 });
        if (token.IsCancellationRequested) { document.Dispose(); token.ThrowIfCancellationRequested(); }
        return document;
    }

    private void StoreIfCurrent(RenderedPreviewKey original, RenderedPreviewKey current, byte[] bytes,
        CancellationToken token)
    {
        lock (_sync)
        {
            token.ThrowIfCancellationRequested();
            RemoveStaleVersionsCore(current);
            if (!SameVersion(original, current)) return;
            for (var node = _recent.First; node is not null;)
            {
                var next = node.Next;
                if (node.Value.Key.Kind == current.Kind && SamePath(node.Value.Key, current)) Remove(node);
                node = next;
            }
            while (_recent.Count >= _maximumEntries || _bytes > _maximumBytes - bytes.Length)
                Remove(_recent.Last!);
            _recent.AddFirst(new Entry(current, bytes));
            _bytes += bytes.Length;
        }
    }

    private void RemoveStaleVersions(RenderedPreviewKey current)
    {
        lock (_sync) RemoveStaleVersionsCore(current);
    }

    private void RemoveStaleVersionsCore(RenderedPreviewKey current)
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
        _bytes -= node.Value.Data.Length;
        _recent.Remove(node);
    }

    private static bool SamePath(RenderedPreviewKey first, RenderedPreviewKey second) =>
        string.Equals(first.Path, second.Path, StringComparison.OrdinalIgnoreCase);
    private static bool SameVersion(RenderedPreviewKey first, RenderedPreviewKey second) =>
        SamePath(first, second) && first.Length == second.Length &&
        first.ModifiedUtcTicks == second.ModifiedUtcTicks && first.CreatedUtcTicks == second.CreatedUtcTicks;

    private sealed record Entry(RenderedPreviewKey Key, byte[] Data);
}
