using System.Windows;
using System.IO;
using Microsoft.Web.WebView2.Core;
using Browser = Microsoft.Web.WebView2.Wpf.WebView2CompositionControl;

namespace QuickPreview;

public partial class MainWindow
{
    private readonly BrowserHost[] _browserHosts;

    private BrowserHost[] RegisterBrowsers() => new BrowserHost[]
    {
        new(this, ModelWebView, () => _modelLoading, next =>
        {
            DisposeModelPreview();
            ModelWebView = next;
        }),
        new(this, PdfWebView, () => _pdfLoading, next =>
        {
            _pdfWebViewConfigured = false;
            PdfWebView = next;
        }),
        new(this, SpreadsheetWebView, () => _spreadsheetLoading, next =>
        {
            ReleaseSpreadsheetDocument();
            SpreadsheetWebView = next;
        }),
        new(this, VideoWebView, () => _webmLoading, next =>
        {
            if (_media.HasWebm) StopMedia();
            next.Focusable = next.IsHitTestVisible = false;
            VideoWebView = next;
        }, VideoView, () => _media.HasWebm)
    };

    private BrowserHost BrowserFor(Browser browser) => _browserHosts.First(host => host.Control == browser);

    private void StopPdfSafely()
    {
        try { PdfWebView.CoreWebView2?.Stop(); }
        catch (Exception error) when (BrowserHost.IsBrowserFailure(error)) { }
    }

    private void DetachBudgetEnvironment()
    {
        try { if (_budgetEnvironment is { } environment) environment.ProcessInfosChanged -= BrowserProcessesChanged; }
        catch (Exception error) when (BrowserHost.IsBrowserFailure(error)) { }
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

    private Task EnsureBrowserAsync(Browser browser, CancellationToken token) =>
        BrowserFor(browser).EnsureAsync(StartBrowserAsync, token);

    private async Task StartBrowserAsync(BrowserHost host)
    {
        var browser = host.Control;
        var creation = _webEnvironmentTask ??= CreateEnvironmentAsync();
        CoreWebView2Environment environment;
        try { environment = await creation.WaitAsync(BrowserHost.StartBudget); }
        catch
        {
            if (ReferenceEquals(creation, _webEnvironmentTask)) _webEnvironmentTask = null;
            throw;
        }
        if (host.Control != browser) return;
        // Do not retain local document history or the model cache between sessions.
        var options = environment.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        await browser.EnsureCoreWebView2Async(environment, options).WaitAsync(BrowserHost.StartBudget);
        if (host.Control != browser) return;
        var core = browser.CoreWebView2;
        core.ProcessFailed += (_, args) =>
        {
            if (args.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or
                CoreWebView2ProcessFailedKind.RenderProcessExited)) return;
            var exited = args.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (host.Control != browser) return;
                if (exited && ReferenceEquals(creation, _webEnvironmentTask))
                {
                    _webEnvironmentTask = null;
                    DetachBudgetEnvironment();
                }
                var affected = BrowserWorkNeeded(host);
                host.Reset();
                if (affected && ((!Preview.IsLoading && IsVisible) ||
                    (Preview.WaitingForExplorer && Preview.Displayed is not null)) && ReferenceEquals(host.View, _visualPreviewView))
                    ShowError("Встроенный просмотрщик завершил работу. Нажмите F5 для повторной загрузки.");
            }));
        };
        ConfigureBrowserResources(core);
    }

    private Task<CoreWebView2Environment>? _webEnvironmentTask;
    private UIElement? _preparingBrowserView;

    private void PrepareHiddenBrowserView(UIElement view)
    {
        RestorePreparingBrowserView();
        if (Preview.PresentationPending)
        {
            _visualPreviewView = view;
            ApplyRepresentationVisibility();
        }
        else
        {
            // A composition browser needs a visible, arranged host to initialize.
            // Keep it transparent and inert while the loading view remains active.
            _preparingBrowserView = view;
            view.Opacity = 0;
            view.IsHitTestVisible = false;
            view.Visibility = Visibility.Visible;
        }
        UpdateLayout();
    }

    private void RestorePreparingBrowserView()
    {
        if (_preparingBrowserView is not { } view) return;
        _preparingBrowserView = null;
        view.Opacity = 1;
        view.IsHitTestVisible = true;
    }
}
