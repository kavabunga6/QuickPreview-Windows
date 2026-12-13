using System.Windows;

namespace QuickPreview;

public partial class MainWindow
{
    private long? _lastNavigationAt;

    private static bool IsOrdinaryRasterPreview(string path) =>
        System.IO.Path.GetExtension(path).ToLowerInvariant() is
            ".png" or ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".bmp" or ".dib" or
            ".gif" or ".tif" or ".tiff" or ".ico" or ".cur" or ".webp";

    private bool ShouldCoalescePreview(string path, bool preserveWindow)
    {
        var now = Environment.TickCount64;
        var repeated = _lastNavigationAt is { } previous && now - previous < 150;
        _lastNavigationAt = preserveWindow ? now : null;
        if (!preserveWindow || RenderedPreviewCache.Shared.HasCandidate(path) || NativePayloadCache.Shared.HasCandidate(path)) return false;
        // An isolated selection starts immediately for every handler. Held
        // arrows still coalesce before another contained parser/decoder starts.
        return repeated;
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
