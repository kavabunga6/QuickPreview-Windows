using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace QuickPreview;

public partial class MainWindow
{
    private bool _pdfWebViewConfigured;
    private IPdfPreviewDocument? _nativePdf;
    private uint _pdfPageIndex;

    private async Task LoadPdfAsync(string path, CancellationToken token)
    {
        _pdfLoading = true;
        try
        {
            PrepareHiddenBrowserView(PdfView);
            await EnsureBrowserAsync(PdfWebView, token);
            token.ThrowIfCancellationRequested();
            ResumeBrowser(PdfWebView);
            if (!_pdfWebViewConfigured)
            {
                PdfWebView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                PdfWebView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                PdfWebView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
                PdfWebView.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = true;
                PdfWebView.CoreWebView2.Settings.IsZoomControlEnabled = true;
                _pdfWebViewConfigured = true;
            }

            await NavigatePdfAsync(new Uri(path, UriKind.Absolute).AbsoluteUri, token);
            token.ThrowIfCancellationRequested();
            _pdfLoading = false;
            FileMetaText.Text += "  •  встроенный PDF-просмотр";
            ShowOnly(PdfView);
        }
        catch (Exception exception) when (BrowserHost.IsBrowserFailure(exception))
        {
            token.ThrowIfCancellationRequested();
            StopPdfSafely();
            IPdfPreviewDocument document = await RustPdfPreview.TryOpenAsync(path, token) ??
                (IPdfPreviewDocument)await NativePdfPreview.OpenAsync(path, token);
            token.ThrowIfCancellationRequested();
            _nativePdf = document;
            _pdfPageIndex = 0;
            FileMetaText.Text += "  •  PDF-просмотр Windows";
            await RenderPdfPageAsync(token);
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            if (Preview.Token == token) _pdfLoading = false;
            QueueBrowserResourceUpdate();
        }
    }

    private async Task NavigatePdfAsync(string uri, CancellationToken token)
    {
        var core = PdfWebView.CoreWebView2;
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigationId = null;
        void Starting(object? sender, CoreWebView2NavigationStartingEventArgs args)
        {
            // A cancelled A request must not cancel a newer A navigation.
            if (token.IsCancellationRequested || !string.Equals(args.Uri, uri, StringComparison.OrdinalIgnoreCase)) return;
            navigationId = args.NavigationId;
        }
        void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId != navigationId) return;
            if (args.IsSuccess) completed.TrySetResult();
            else completed.TrySetException(new InvalidOperationException("Не удалось загрузить PDF-просмотр."));
        }
        void Crashed(object? sender, CoreWebView2ProcessFailedEventArgs args)
        {
            if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited or CoreWebView2ProcessFailedKind.RenderProcessExited)
                completed.TrySetException(new InvalidOperationException("Встроенный PDF-просмотрщик завершил работу."));
        }
        core.ProcessFailed += Crashed;
        core.NavigationStarting += Starting;
        core.NavigationCompleted += Completed;
        try
        {
            token.ThrowIfCancellationRequested();
            core.Navigate(uri);
            // Keep the previous PDF concealed until THIS navigation has finished.
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
        }
        finally
        {
            try
            {
                core.ProcessFailed -= Crashed;
                core.NavigationStarting -= Starting;
                core.NavigationCompleted -= Completed;
            }
            catch (Exception error) when (BrowserHost.IsBrowserFailure(error)) { }
        }
    }

    private async Task RenderPdfPageAsync(CancellationToken cancellationToken)
    {
        var document = _nativePdf;
        if (document is null) return;
        var pageIndex = _pdfPageIndex;
        PreviousPdfPageButton.IsEnabled = false;
        NextPdfPageButton.IsEnabled = false;
        var image = await document.RenderAsync(pageIndex, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!ReferenceEquals(_nativePdf, document) || _pdfPageIndex != pageIndex) return;
        NativePdfImage.Source = image;
        PdfPageText.Text = $"Страница {pageIndex + 1} из {document.PageCount}";
        PreviousPdfPageButton.IsEnabled = pageIndex > 0;
        NextPdfPageButton.IsEnabled = pageIndex + 1 < document.PageCount;
        ShowOnly(NativePdfView);
    }

    private async void ChangePdfPage(int offset)
    {
        if (_nativePdf is null || Preview.Token is not { } token) return;
        var next = (long)_pdfPageIndex + offset;
        if (next < 0 || next >= _nativePdf.PageCount) return;
        _pdfPageIndex = (uint)next;
        try { await RenderPdfPageAsync(token); }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (!token.IsCancellationRequested) ShowError(exception.Message); }
    }

    private void PreviousPdfPageButton_Click(object sender, RoutedEventArgs e) => ChangePdfPage(-1);
    private void NextPdfPageButton_Click(object sender, RoutedEventArgs e) => ChangePdfPage(1);
}
