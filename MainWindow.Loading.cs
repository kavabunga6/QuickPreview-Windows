using System.Windows;

namespace QuickPreview;

public partial class MainWindow
{
    private long? _lastRasterNavigationAt;

    private static bool IsOrdinaryRasterPreview(string path) =>
        System.IO.Path.GetExtension(path).ToLowerInvariant() is
            ".png" or ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".bmp" or ".dib" or
            ".gif" or ".tif" or ".tiff" or ".ico" or ".cur" or ".webp";

    private bool ShouldCoalescePreview(string path, bool preserveWindow)
    {
        var now = Environment.TickCount64;
        var raster = IsOrdinaryRasterPreview(path);
        var repeatedRaster = raster && _lastRasterNavigationAt is { } previous && now - previous < 150;
        _lastRasterNavigationAt = preserveWindow && raster ? now : null;
        if (!preserveWindow || RenderedPreviewCache.Shared.HasCandidate(path)) return false;
        // An isolated ordinary-image selection can start immediately. Held
        // arrows still coalesce before starting another contained decoder;
        // complex documents/models retain their existing delay.
        return !raster || repeatedRaster;
    }

    private async Task ShowLoadingHintWhenSlowAsync(CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromMilliseconds(250), token); }
        catch (OperationCanceledException) { return; }

        // A completed, replaced or hidden preview must never reveal an old hint.
        if (!token.IsCancellationRequested && _previewCancellation?.Token == token &&
            _previewLoading && IsVisible && !_presentationPending && WindowState != WindowState.Minimized &&
            ReferenceEquals(_visualPreviewView, LoadingView))
            LoadingView.Opacity = 1;
    }
}
