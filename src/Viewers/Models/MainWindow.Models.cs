using System.Windows.Media;

namespace QuickPreview;

public partial class MainWindow
{
    private ModelPreviewSession? _modelSession;

    private async Task LoadModelAsync(string path, CancellationToken token, Dictionary<string, string>? preparedFiles = null)
    {
        _modelLoading = true;
        ModelPreviewSession? session = null;
        try
        {
            session = preparedFiles is null
                ? await ModelPreviewService.CreateSessionAsync(path, token)
                : new ModelPreviewSession(preparedFiles, token);
            token.ThrowIfCancellationRequested();
            PrepareHiddenBrowserView(ModelView);
            await EnsureBrowserAsync(ModelWebView, token);
            token.ThrowIfCancellationRequested();
            ResumeBrowser(ModelWebView);
            _modelSession = session;
            var color = (System.Windows.Application.Current.Resources["PreviewBackgroundBrush"] as SolidColorBrush)?.Color;
            session.Attach(ModelWebView.CoreWebView2, color is { } value && value.R + value.G + value.B > 384);
            var info = await session.Ready.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            _modelLoading = false;
            FileMetaText.Text += $"  •  {info.Summary}";
            ShowOnly(ModelView);
        }
        catch
        {
            session?.Dispose();
            if (ReferenceEquals(_modelSession, session)) _modelSession = null;
            throw;
        }
        finally
        {
            if (Preview.Token == token) _modelLoading = false;
            QueueBrowserResourceUpdate();
        }
    }

    private void DisposeModelPreview()
    {
        _modelSession?.Dispose();
        _modelSession = null;
    }
}
