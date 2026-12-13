using System.IO;

namespace QuickPreview;

public partial class MainWindow
{
    private bool _webmLoading;

    private async Task LoadWebmAsync(string path, CancellationToken token)
    {
        _webmLoading = true;
        WebmSession? session = null;
        try
        {
            PrepareHiddenBrowserView(VideoView);
            await EnsureBrowserAsync(VideoWebView, token);
            token.ThrowIfCancellationRequested();
            ResumeBrowser(VideoWebView);
            session = new WebmSession(VideoWebView.CoreWebView2, path);
            await _media.PrepareWebmAsync(session, token);
            token.ThrowIfCancellationRequested();
            // Chromium can wait for a visible host before decoding a frame.
            // Show the controls first and defer playback until Explorer confirms.
            PresentMedia();
        }
        catch (Exception error)
        {
            token.ThrowIfCancellationRequested();
            // Retain the Windows player on systems without a working WebView2 runtime.
            if (BrowserHost.IsBrowserFailure(error) && session is null) LoadVideo(path);
            else if (error is TimeoutException) throw new IOException("Видео не ответило вовремя.", error);
            else throw;
        }
        finally
        {
            if (_previewCancellation?.Token == token) _webmLoading = false;
            QueueBrowserResourceUpdate();
        }
    }
}
