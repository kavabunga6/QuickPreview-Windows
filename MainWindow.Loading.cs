using System.Windows;

namespace QuickPreview;

public partial class MainWindow
{
    private static bool IsOrdinaryRasterPreview(string path) =>
        System.IO.Path.GetExtension(path).ToLowerInvariant() is
            ".png" or ".jpg" or ".jpeg" or ".jpe" or ".jfif" or ".bmp" or ".dib" or
            ".gif" or ".tif" or ".tiff" or ".ico" or ".cur" or ".webp";

    private async Task ShowLoadingHintWhenSlowAsync(CancellationToken token)
    {
        try { await Task.Delay(TimeSpan.FromMilliseconds(250), token); }
        catch (OperationCanceledException) { return; }

        // A completed, replaced or hidden preview must never reveal an old hint.
        if (Preview.IsCurrent(token) &&
            Preview.IsLoading && IsVisible && !Preview.PresentationPending && WindowState != WindowState.Minimized &&
            ReferenceEquals(_visualPreviewView, LoadingView))
            LoadingView.Opacity = 1;
    }
}
