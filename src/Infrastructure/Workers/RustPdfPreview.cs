using System.Windows.Media.Imaging;
using System.IO;

namespace QuickPreview;

internal sealed class RustPdfPreview : IPdfPreviewDocument
{
    private readonly string _path;
    private readonly FileStamp _stamp;
    private readonly Dictionary<uint, BitmapSource> _pages = new();
    private readonly LinkedList<uint> _recent = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    public uint PageCount { get; }

    private RustPdfPreview(string path, RustPdfFrame first, FileStamp stamp)
    {
        _path = path;
        _stamp = stamp;
        PageCount = first.PageCount;
        _pages.Add(0, first.Image);
        _recent.AddFirst(0);
    }

    internal static async Task<RustPdfPreview?> TryOpenAsync(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stamp = await ReadStampAsync(path, token);
        if (!RustPreviewBackend.IsAvailable) return null;
        RustPdfFrame? first;
        try { first = await RustPreviewBackend.TryPdfAsync(path, 0, token); }
        catch (WorkerUnavailableException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
        token.ThrowIfCancellationRequested();
        if (first is null) return null;
        if (await ReadStampAsync(path, token) != stamp) throw Changed();
        return new RustPdfPreview(path, first, stamp);
    }

    public async Task<BitmapSource> RenderAsync(uint pageIndex, CancellationToken cancellationToken)
    {
        if (pageIndex >= PageCount) throw new ArgumentOutOfRangeException(nameof(pageIndex));
        await _gate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await ReadStampAsync(_path, cancellationToken) != _stamp) throw Changed();
            if (_pages.TryGetValue(pageIndex, out var cached))
            {
                _recent.Remove(pageIndex); _recent.AddFirst(pageIndex);
                return cached;
            }
            var frame = await RustPreviewBackend.TryPdfAsync(_path, pageIndex, cancellationToken)
                ?? throw new NotSupportedException("Rust-обработчик PDF недоступен.");
            cancellationToken.ThrowIfCancellationRequested();
            if (frame.PageCount != PageCount || await ReadStampAsync(_path, cancellationToken) != _stamp) throw Changed();
            while (_pages.Count >= 2)
            {
                _pages.Remove(_recent.Last!.Value); _recent.RemoveLast();
            }
            _pages.Add(pageIndex, frame.Image); _recent.AddFirst(pageIndex);
            return frame.Image;
        }
        finally { _gate.Release(); }
    }

    private sealed record FileStamp(long Length, DateTime Modified, DateTime Created);
    private static async Task<FileStamp> ReadStampAsync(string path, CancellationToken token) =>
        await FolderPreviewService.RunBoundedAsync<FileStamp?>(ct =>
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            if (file.Length > 256L * 1024 * 1024)
                throw new NotSupportedException("PDF больше 256 МБ для быстрого предпросмотра.");
            return new FileStamp(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
        }, null, token, path: path).ConfigureAwait(false) ?? throw Changed();
    private static InvalidOperationException Changed() => new("Документ PDF изменился. Откройте предпросмотр заново.");
}
