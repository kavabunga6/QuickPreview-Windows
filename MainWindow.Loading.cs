using System.Windows;

namespace QuickPreview;

public partial class MainWindow
{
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
