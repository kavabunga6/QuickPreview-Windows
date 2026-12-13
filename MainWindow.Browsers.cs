using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Browser = Microsoft.Web.WebView2.Wpf.WebView2CompositionControl;

namespace QuickPreview;

public partial class MainWindow
{
    private static readonly TimeSpan BrowserStartBudget = TimeSpan.FromSeconds(12);

    private static bool IsBrowserFailure(Exception error) => error is WebView2RuntimeNotFoundException or
        InvalidOperationException or COMException or DllNotFoundException or BadImageFormatException or
        FileNotFoundException or TimeoutException or NotSupportedException;

    private void StopPdfSafely()
    {
        try { PdfWebView.CoreWebView2?.Stop(); }
        catch (Exception error) when (IsBrowserFailure(error)) { }
    }

    private void DetachBudgetEnvironment()
    {
        try { if (_budgetEnvironment is { } environment) environment.ProcessInfosChanged -= BrowserProcessesChanged; }
        catch (Exception error) when (IsBrowserFailure(error)) { }
        _budgetEnvironment = null;
    }

    // The loader lives for the process. WebView2 rejects setting its path again
    // after the first load, even when the last browser has exited after idle.
    private static readonly Lazy<string> BrowserDataFolder = new(() =>
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "WebView2Loader.dll")))
            CoreWebView2Environment.SetLoaderDllFolderPath(AppContext.BaseDirectory);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "QuickPreview", "WebView2");
    });

    private static Task<CoreWebView2Environment> CreateEnvironmentAsync() =>
        CoreWebView2Environment.CreateAsync(userDataFolder: BrowserDataFolder.Value);

    // Only the wait belongs to the file. The shared creation is bounded separately
    // and may finish successfully after that file has been superseded.
    private async Task EnsureBrowserAsync(Browser browser, CancellationToken token)
    {
        // A composition control can capture frames as soon as it has a layout,
        // even before its CoreWebView2 exists. Attach only on actual demand.
        if (browser.Parent is null)
        {
            var host = browser == PdfWebView ? PdfView : browser == ModelWebView ? ModelView :
                browser == VideoWebView ? VideoSurface : browser == SpreadsheetWebView ? SpreadsheetView :
                throw new InvalidOperationException();
            host.Children.Add(browser);
            UpdateLayout();
        }
        var initialization = browser == PdfWebView ? _pdfInitializationTask ??= StartBrowserAsync(browser) :
            browser == ModelWebView ? _modelInitializationTask ??= StartBrowserAsync(browser) :
            browser == VideoWebView ? _videoInitializationTask ??= StartBrowserAsync(browser) :
            _spreadsheetInitializationTask ??= StartBrowserAsync(browser);
        try
        {
            await initialization.WaitAsync(BrowserStartBudget, token);
            if (browser.Parent is null) throw new InvalidOperationException("Просмотрщик уже заменён.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = ObserveAbandonedStartAsync(browser, initialization);
            throw;
        }
        catch (Exception exception)
        {
            ResetFailedStart(browser, initialization);
            throw new InvalidOperationException("Не удалось запустить встроенный просмотрщик.", exception);
        }
    }

    private async Task ObserveAbandonedStartAsync(Browser browser, Task initialization)
    {
        try { await initialization; }
        catch { ResetFailedStart(browser, initialization); }
    }

    private void ResetFailedStart(Browser browser, Task initialization)
    {
        if (browser.Parent is null || Dispatcher.HasShutdownStarted) return;
        var current = browser == PdfWebView ? _pdfInitializationTask :
            browser == ModelWebView ? _modelInitializationTask :
            browser == VideoWebView ? _videoInitializationTask : _spreadsheetInitializationTask;
        if (ReferenceEquals(initialization, current)) ReplaceBrowser(browser);
    }

    private async Task StartBrowserAsync(Browser browser)
    {
        var creation = _webEnvironmentTask ??= CreateEnvironmentAsync();
        CoreWebView2Environment environment;
        try { environment = await creation.WaitAsync(BrowserStartBudget); }
        catch
        {
            if (ReferenceEquals(creation, _webEnvironmentTask)) _webEnvironmentTask = null;
            throw;
        }
        if (browser.Parent is null) return;
        // Do not retain local document history or the model cache between sessions.
        var options = environment.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        await browser.EnsureCoreWebView2Async(environment, options).WaitAsync(BrowserStartBudget);
        if (browser.Parent is null) return;
        var core = browser.CoreWebView2;
        core.ProcessFailed += (_, args) =>
        {
            if (args.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or
                CoreWebView2ProcessFailedKind.RenderProcessExited)) return;
            var exited = args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (browser.Parent is null) return;
                if (exited && ReferenceEquals(creation, _webEnvironmentTask))
                {
                    _webEnvironmentTask = null;
                    DetachBudgetEnvironment();
                }
                var parentView = browser == VideoWebView ? VideoView : browser.Parent;
                var affected = BrowserWorkNeeded(browser);
                ReplaceBrowser(browser);
                if (affected && ((!_previewLoading && IsVisible) ||
                    (AwaitingExplorerConfirmation && _displayed is not null)) && ReferenceEquals(parentView, _visualPreviewView))
                    ShowError("Встроенный просмотрщик завершил работу. Нажмите F5 для повторной загрузки.");
            }));
        };
        ConfigureBrowserResources(core);
    }

    private void ReplaceBrowser(Browser failed)
    {
        if (failed.Parent is not Grid parent) return;
        var fresh = new Browser { Name = failed.Name };
        if (failed == ModelWebView)
        {
            DisposeModelPreview();
            ModelWebView = fresh;
            _modelInitializationTask = null;
        }
        else if (failed == SpreadsheetWebView)
        {
            ReleaseSpreadsheetDocument();
            SpreadsheetWebView = fresh;
            _spreadsheetInitializationTask = null;
        }
        else if (failed == VideoWebView)
        {
            if (_webm is not null) StopMedia();
            fresh.Focusable = fresh.IsHitTestVisible = false;
            VideoWebView = fresh;
            _videoInitializationTask = null;
        }
        else if (failed == PdfWebView)
        {
            PdfWebView = fresh;
            _pdfWebViewConfigured = false;
            _pdfInitializationTask = null;
        }
        else return;

        UnregisterName(failed.Name);
        parent.Children.Remove(failed);
        try { failed.Dispose(); } catch (Exception error) when (IsBrowserFailure(error)) { }
        RegisterName(fresh.Name, fresh);
    }
}
