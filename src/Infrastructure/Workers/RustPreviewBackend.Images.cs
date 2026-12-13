using System.IO;

namespace QuickPreview;

internal static partial class RustPreviewBackend
{
    internal static Task<RenderedPreview?> TryPrefetchImageAsync(string kind, string path, CancellationToken token) =>
        TryImageCoreAsync(kind, path, token, prefetch: true);

    private static async Task<RenderedPreview?> TryImageCoreAsync(string kind, string path,
        CancellationToken token, bool prefetch)
    {
        if (!IsAvailable) return null;
        var key = await RenderedPreviewCache.CreateKeyAsync("rust:" + kind, path, token);
        token.ThrowIfCancellationRequested();
        if (prefetch && key is null) return null;
        if (key is not null && RenderedPreviewCache.Shared.TryGet(key, out var cached))
        {
            token.ThrowIfCancellationRequested();
#if DEBUG
            if (!prefetch && DecodeTiming.Current.Value is { } timing)
            {
                timing.CacheHit = true;
                timing.Stage = "кэш";
            }
#endif
            return cached;
        }
        // Speculation is optional: avoid reading large sources in the
        // background even though explicit foreground previews support them.
        if (prefetch && key is { Length: > 8L * 1024 * 1024 }) return null;
        var result = await RunAsync(kind, path, null, (directory, status) =>
            new RenderedPreview(status.SharedImage ?? PreviewBitmapTransport.Read(Path.Combine(directory, "preview.bgra"), token), status.Summary), token, prefetch);
        if (result is not null) await RenderedPreviewCache.Shared.StoreIfCurrentAsync(key, result, token);
        token.ThrowIfCancellationRequested();
        return result;
    }
}
