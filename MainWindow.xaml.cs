using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Web.WebView2.Core;
using FontFamily = System.Windows.Media.FontFamily;

namespace QuickPreview;

public partial class MainWindow : Window
{
    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotTopmost = new(-2);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoActivate = 0x0010;
    private const int SwRestore = 9;

    private static readonly double[] ImageZoomSteps =
    {
        0.05, 0.10, 0.125, 0.25, 0.33, 0.50, 0.67, 0.75, 1.0, 1.25, 1.50, 2.0, 3.0, 4.0, 6.0, 8.0
    };

    private readonly List<string> _navigationPaths = new();
    // Current request can be ahead of the visible frame during a retained photo swap.
    private string? _currentPath;
    private sealed record DisplayedFile(string Path, bool IsDirectory);
    private DisplayedFile? _displayed;
    private Func<ProcessStartInfo, Process?> _launch = Process.Start;
    private bool _currentPathIsDirectory;
    private int _navigationIndex = -1;
    private bool _pdfWebViewConfigured;
    private Task<CoreWebView2Environment>? _webEnvironmentTask;
    private ModelPreviewSession? _modelSession;
    private IPdfPreviewDocument? _nativePdf;
    private uint _pdfPageIndex;
    private CancellationTokenSource? _previewCancellation;
    private Task _navigationTail = Task.CompletedTask;
    private int _navigationEpoch;
    private double _imageNaturalWidth;
    private double _imageNaturalHeight;
    private double _imageZoom = 1;
    private bool _imageFitMode = true;
    private bool _imagePanning;
    private bool _presentationPending;
    private UIElement? _preparingBrowserView;
    private bool _activatePreparedPreview;
    internal bool IsPreviewOpenOrPending => IsVisible || _presentationPending;
    private System.Windows.Point _imagePanStart;
    private double _imagePanHorizontalOffset;
    private double _imagePanVerticalOffset;

    public MainWindow()
    {
        InitializeComponent();
        _browserHosts = RegisterBrowsers();
        _media = new MediaController(VideoMedia);
        _media.Changed += UpdateMediaPosition;
        _media.Failed += message => { StopMedia(); ShowError(message); };
        AudioVolumeSlider.ValueChanged += VolumeSlider_ValueChanged;
        VideoVolumeSlider.ValueChanged += VolumeSlider_ValueChanged;
        SyncVolumeControls();
        InitializePreviewResourcePolicy();
        StateChanged += (_, _) =>
        {
            if (IsVisible && !_previewLoading && _visualPreviewView is { } view)
                SizePresentedView(view);
        };
        InitializePreviewTools();
        InitializeOriginLifetimeMonitoring();
    }

    public void ShowPreview(string path, bool activateWindow = true)
    {
        _navigationEpoch++;
        _ = ShowPreviewAsync(path, rebuildNavigation: true, activateWindow: activateWindow);
    }

    internal void UpdatePreviewFromExplorer(string path)
    {
        if (!IsFollowingSelection || (string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase) && !IsComparingImages)) return;
        _ = ShowPreviewAsync(path, rebuildNavigation: false, activateWindow: false, preserveWindow: IsVisible);
    }

    private Task ShowPreviewAsync(string path, bool rebuildNavigation, bool activateWindow = true,
        bool preserveWindow = false, bool preferSource = false) =>
        LoadRequestAsync(path, rebuildNavigation, activateWindow, preserveWindow, preferSource, null,
            confirmExplorer: preserveWindow && AwaitingExplorerConfirmation);

    private async Task LoadRequestAsync(string path, bool rebuildNavigation, bool activateWindow,
        bool preserveWindow, bool preferSource, string? comparisonPath, bool confirmExplorer = false)
    {
        AwaitingExplorerConfirmation = confirmExplorer;
        _media.CancelPending();
        SelectPrefetchTarget(path);
        ClosePreviewSearch();
        if (rebuildNavigation) ResetBrowsingSession();
        ResetComparison();
        CancelIdleCleanup();
        TrimCachesIfNeeded();
        var retainImage = preserveWindow && IsVisible && ImageView.IsVisible &&
            PreviewImage.Source is not null && !_sourceSelected && IsOrdinaryRasterPreview(path);
        if (!retainImage) SetDisplayed(null);
        PinFileButton.IsEnabled = false;
        RefreshFileButton.IsEnabled = false;
        _previewCancellation?.Cancel();
        _previewCancellation?.Dispose();
        _previewCancellation = new CancellationTokenSource();
        var token = _previewCancellation.Token;
        ClearPendingImageHeader();
        _retainingImageDuringLoad = retainImage;

        _currentPath = path;
        _currentPathIsDirectory = false;
        _previewLoading = true;
        _presentationPending = !IsVisible;
        _activatePreparedPreview = activateWindow;
        if (!preserveWindow) ResetWindowSizingSession();
        _preferSourceWindow = preferSource;
        _preparedBounds = null;
        DebugBeginPreview(path, token);
        if (rebuildNavigation) RecordResourceSample("opening");
        try
        {
            var coalescePreview = ShouldCoalescePreview(path, preserveWindow);
            ResetViews(preserveImage: retainImage);
            if (IsVisible && !_presentationPending && WindowState != WindowState.Minimized)
                _ = ShowLoadingHintWhenSlowAsync(token);
            if (_presentationPending)
            {
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                // Keep the host stable until the selected file is confirmed. Repeated
                // resizes of hidden layered windows queue native surfaces until Show.
                Visibility = Visibility.Hidden;
                var handle = new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle();
                var source = System.Windows.Interop.HwndSource.FromHwnd(handle);
                // EnsureHandle alone intentionally leaves RootVisual unset until
                // Show. Connect it now so a cold WebView2 has a parent HWND while
                // the top-level window stays hidden during preparation.
                if (source is { RootVisual: null }) source.RootVisual = this;
                ApplyTemplate();
            }
            else if (preserveWindow)
            {
                KeepAboveOriginExplorer();
            }
            if (retainImage)
                FileMetaText.Text = $"Загружаем {Path.GetFileName(path)}…";
            else
            {
                FileNameText.Text = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                FileMetaText.Text = "Читаем свойства…";
            }
            // Coalesce key repeats before starting parsers and browser navigations.
            // While another photo is prepared, keep the displayed image/title
            // together and replace both only when the new bitmap is ready.
            if (coalescePreview)
                await Task.Delay(80, token);
            DebugAfterCoalescing();
            var pathInfo = await FolderPreviewService.ReadPathInfoAsync(path, token);
            token.ThrowIfCancellationRequested();
            if (pathInfo is null) throw new IOException("Свойства файла временно недоступны. Откройте его в Проводнике.");
            if (!pathInfo.Exists) throw new FileNotFoundException("Файл больше не существует.", path);
            _currentPathIsDirectory = pathInfo.IsDirectory;
            if (retainImage && pathInfo.IsDirectory)
            {
                // A folder may have an image-like extension; use its ordinary
                // folder flow rather than retaining a picture indefinitely.
                retainImage = false;
                ClearPendingImageHeader();
                ResetViews();
            }
            if (retainImage) PreparePendingImageHeader(path, pathInfo);
            else PopulateHeader(path, pathInfo);
            if (rebuildNavigation && !ExplorerSelectionService.HasOriginWindow)
                await BuildNavigationAsync(path, token);
            _sourceProbeTask = ConfigureRepresentationsAsync(path, token, preferSource);
            token.ThrowIfCancellationRequested();
            DebugAfterMetadata();
            if (WindowState == WindowState.Minimized)
            {
                _reloadAfterMinimize = path;
                _restoreSourceAfterMinimize = _sourceSelected;
                _previewCancellation.Cancel();
                return;
            }
            if (comparisonPath is null || pathInfo.IsDirectory ||
                !await TryCompareImagesAsync(path, comparisonPath, token))
                await LoadPreviewAsync(path, pathInfo, token);
            token.ThrowIfCancellationRequested();
            if (!AwaitingExplorerConfirmation) DebugCompletePreview();
            KeepAboveOriginExplorer();
        }
        catch (Exception exception)
        {
            if (token.IsCancellationRequested || !string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase))
                return;

            // Cancellation of *this request* was checked above. A renderer
            // that cancels on its own (e.g. a browser crash) is a visible failure.
            ShowError($"Не удалось открыть предпросмотр.\n{exception.Message}");
            if (!AwaitingExplorerConfirmation) DebugCompletePreview(failed: true);
            KeepAboveOriginExplorer();
        }
        finally
        {
            if (_previewCancellation?.Token == token && !AwaitingExplorerConfirmation)
            {
                var unshown = _presentationPending && !IsVisible;
                _previewLoading = false;
                LoadingView.Opacity = 0;
                _presentationPending = false;
                if (unshown) HidePreviewWithoutRestoringOriginFocus();
            }
            QueueBrowserResourceUpdate();
        }
    }

    public void HidePreview() => HidePreviewCore(restoreFocus: true);

    internal void HidePreviewWithoutRestoringOriginFocus() => HidePreviewCore(restoreFocus: false);

    private void HidePreviewCore(bool restoreFocus)
    {
        CancelImagePrefetch();
        RenderedPreviewCache.Shared.TrimForHide(_displayed?.Path);
        DebugCancelPreview();
        ClearPendingImageHeader();
        _lastNavigationAt = null;
        ResetWindowSizingSession();
        var restoreExplorerFocus = restoreFocus && IsVisible && ExplorerSelectionService.HasOriginWindow;
        _presentationPending = false;
        _preparedBounds = null;
        LoadingView.Opacity = 0;
        AwaitingExplorerConfirmation = false;
        _navigationEpoch++;
        ResetBrowserLoadingState();
        _previewLoading = false;
        Hide();
        RestorePreparingBrowserView();
        _previewCancellation?.Cancel();
        _previewCancellation?.Dispose();
        _previewCancellation = null;
        var lastViewer = _browserHosts.FirstOrDefault(host => host.View == _visualPreviewView && host.Active)?.Control;
        ReleasePdfDocument();
        ReleaseSpreadsheetDocument();
        ResetRepresentations();
        DisposeModelPreview();
        StopMedia();
        PreviewImage.Source = null;
        InfoThumbnail.Source = null;
        _nativePdf = null;
        NativePdfImage.Source = null;
        FolderEntriesList.ItemsSource = null;
        FolderStatusText.Text = string.Empty;
        FolderEmptyText.Text = string.Empty;
        ArchiveEntriesList.ItemsSource = null;
        TableRowsList.ItemsSource = null;
        _currentPath = null;
        _currentPathIsDirectory = false;
        SetDisplayed(null);
        ResetComparison();
        ResetBrowsingSession();
        ClosePreviewSearch();
        ResetAudioArtwork();
        PreviewText.Clear();
        _navigationPaths.Clear();
        _navigationIndex = -1;
        ScheduleIdleCleanup(lastViewer);
        RecordResourceSample("hidden");

        if (restoreExplorerFocus)
            ExplorerSelectionService.RestoreOriginFocus();
        ExplorerSelectionService.ForgetOriginWindow();
    }

    private void BringPreviewToFront(bool activateWindow)
    {
        if (!IsVisible)
        {
            if (_preparedBounds is { } bounds)
            {
                _preparedBounds = null;
                ApplyPreviewBounds(bounds);
            }
            ShowActivated = activateWindow;
            Show();
        }

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        if (!activateWindow)
        {
            // HWND_TOP alone can leave a newly shown background-process window
            // behind Explorer. Return to the normal band in the same UI turn.
            _ = SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpShowWindow | SwpNoActivate);
            _ = SetWindowPos(handle, HwndNotTopmost, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpShowWindow | SwpNoActivate);
            return;
        }

        _ = ShowWindow(handle, SwRestore);

        // A background tray process is not always allowed to activate itself. Moving the
        // preview through the topmost band makes it visible, then immediately returns it
        // to the normal window band so it does not stay above every other application.
        _ = SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpShowWindow);
        _ = SetWindowPos(handle, HwndNotTopmost, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpShowWindow);
        _ = BringWindowToTop(handle);
        _ = SetForegroundWindow(handle);
        Activate();
        Focus();
    }

    internal bool KeepAboveOriginExplorer()
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
            return false;
        var foreground = GetForegroundWindow();
        if (!ExplorerSelectionService.IsOriginWindow(foreground) || !ExplorerSelectionService.IsOriginTabActive)
            return false;
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return false;

        if (IsWindowAbove(handle, foreground)) return true;
        if (GetForegroundWindow() != foreground) return false;
        _ = SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        if (IsWindowAbove(handle, foreground)) return true;
        if (GetForegroundWindow() != foreground) return false;

        // Background-process foreground policy can ignore HWND_TOP. A transient
        // trip through the topmost band also handles that case without activation.
        _ = SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        _ = SetWindowPos(handle, HwndNotTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        return IsWindowAbove(handle, foreground);
    }

    private static bool IsWindowAbove(IntPtr window, IntPtr other)
    {
        const uint previousWindow = 3; // GW_HWNDPREV: immediately above this window
        var current = GetWindow(other, previousWindow);
        var visited = new HashSet<IntPtr>();
        for (var count = 0; current != IntPtr.Zero && count < 512 && visited.Add(current); count++)
        {
            if (current == window) return true;
            current = GetWindow(current, previousWindow);
        }
        return false;
    }

    private async Task LoadPreviewAsync(string path, PreviewPathInfo pathInfo, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var route = PreviewRouter.Select(path, pathInfo.IsDirectory);
        if (route.RustKind is { } kind && await TryLoadRustPreviewAsync(kind, path, token)) return;

        var handler = route.ProbeText && await LooksLikeTextAsync(path, pathInfo.Length, token)
            ? PreviewKind.Text : route.Fallback;
        token.ThrowIfCancellationRequested();
        switch (handler)
        {
            case PreviewKind.Folder:
                await LoadFolderPreviewAsync(path, token);
                break;
            case PreviewKind.Pdf:
                await LoadPdfAsync(path, token);
                break;
            case PreviewKind.Model3D:
                await LoadModelAsync(path, token);
                break;
            case PreviewKind.Drawing:
            case PreviewKind.ExtendedImage:
                await LoadRenderedImageAsync(path, drawing: handler == PreviewKind.Drawing, token);
                break;
            case PreviewKind.NativeImage:
                await LoadNativeImageAsync(path, token);
                break;
            case PreviewKind.Svg:
                var image = await SvgPreviewService.LoadAsync(path, token);
                token.ThrowIfCancellationRequested();
                ShowBitmap(image, "SVG · векторное изображение");
                break;
            case PreviewKind.Font:
                var font = FontPreviewService.Load(path);
                FontNameText.Text = font.Name;
                FontDetailsText.Text = font.Details;
                FontSamplesPanel.SetValue(System.Windows.Documents.TextElement.FontFamilyProperty, font.Family);
                FileMetaText.Text += "  •  образец шрифта";
                ShowOnly(FontView);
                break;
            case PreviewKind.Document:
                var document = await DocumentPreviewService.LoadAsync(path, token);
                token.ThrowIfCancellationRequested();
                ShowTextContent(document.Text, document.Summary, document.IsMonospaced, document.IsTruncated);
                break;
            case PreviewKind.Table:
                await LoadTableAsync(path, token);
                break;
            case PreviewKind.Technical:
                await LoadTechnicalAsync(path, token);
                break;
            case PreviewKind.Archive:
                await LoadArchiveAsync(path, token);
                break;
            case PreviewKind.Spreadsheet:
                await LoadSpreadsheetAsync(path, token);
                break;
            case PreviewKind.Office:
                await LoadOfficeAsync(path, token);
                break;
            case PreviewKind.Text:
                await LoadTextAsync(path, pathInfo.Length, token);
                break;
            case PreviewKind.Audio:
                LoadAudio(path, pathInfo.Length, token);
                break;
            case PreviewKind.Webm:
                await LoadWebmAsync(path, token);
                break;
            case PreviewKind.Video:
                LoadVideo(path);
                break;
            case PreviewKind.SystemPreview:
                await LoadSystemPreviewAsync(path, token);
                break;
            default:
                throw new InvalidOperationException($"Unknown preview handler: {handler}");
        }
    }

    private async Task LoadTextAsync(string path, long length, CancellationToken token)
    {
        const int maximumBytes = 2 * 1024 * 1024;
        var buffer = await BoundedFileReader.ReadAsync(path, maximumBytes, token);
        var prepared = await Task.Run(() => PrepareText(path, buffer, length, token), token);
        token.ThrowIfCancellationRequested();
        if (!string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase)) return;
        PreviewText.Text = prepared.Text;
        PreviewText.ScrollToHome();
        if (!string.IsNullOrWhiteSpace(prepared.Status)) FileMetaText.Text += $"  •  {prepared.Status}";
        ShowOnly(TextView);
    }

    private static (string Text, string Status) PrepareText(string path, byte[] buffer, long length, CancellationToken token)
    {
        const int maximumBytes = 2 * 1024 * 1024;
        token.ThrowIfCancellationRequested();
        var text = DecodeText(buffer);
        var status = string.Empty;
        if (length <= maximumBytes)
        {
            try
            {
                var extension = Path.GetExtension(path);
                if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
                {
                    text = FormatJson(text);
                    status = "форматировано";
                }
                else if (extension.Equals(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    text = FormatXml(text);
                    status = "форматировано";
                }
            }
            catch (JsonException exception)
            {
                var line = exception.LineNumber is null ? string.Empty : $", строка {exception.LineNumber.Value + 1}";
                status = $"исходный текст — ошибка JSON{line}";
            }
            catch (XmlException exception)
            {
                var line = exception.LineNumber > 0 ? $", строка {exception.LineNumber}" : string.Empty;
                status = $"исходный текст — ошибка XML{line}";
            }
        }
        if (text.Length > maximumBytes)
        {
            text = text[..maximumBytes];
            status += " · форматированный текст ограничен";
        }
        if (length > maximumBytes)
            status = $"показаны первые {FormatFileSize(maximumBytes)} из {FormatFileSize(length)}";
        token.ThrowIfCancellationRequested();
        return (text, status);
    }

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
            if (_previewCancellation?.Token == token) _pdfLoading = false;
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
            if (_previewCancellation?.Token == token) _modelLoading = false;
            QueueBrowserResourceUpdate();
        }
    }

    private void DisposeModelPreview()
    {
        _modelSession?.Dispose();
        _modelSession = null;
    }

    private async Task LoadRenderedImageAsync(string path, bool drawing, CancellationToken token)
    {
        try
        {
            var preview = drawing ? await DrawingPreviewService.LoadAsync(path, token) :
                await ExtendedImagePreviewService.LoadAsync(path, token);
            token.ThrowIfCancellationRequested();
            ShowBitmap(preview.Image, preview.Summary);
        }
        catch (NotSupportedException) when (!drawing && !token.IsCancellationRequested &&
            Path.GetExtension(path).ToLowerInvariant() is ".jxr" or ".hdp" or ".wdp")
        {
            // Optional WIC codecs can support camera/JPEG-XR variants unavailable to
            // the bundled decoder; retain those installed Windows capabilities.
            await LoadNativeImageAsync(path, token);
        }
    }

    private void ShowBitmap(BitmapSource image, string summary)
    {
        EndImagePan();
        ImageScrollViewer.ScrollToHorizontalOffset(0);
        ImageScrollViewer.ScrollToVerticalOffset(0);
        var request = _previewCancellation;
        FitWindowToImage(image);
        if (!ReferenceEquals(request, _previewCancellation) || request is { IsCancellationRequested: true }) return;
        // Native window resizing can re-enter WPF rendering. Keep the old
        // bitmap/header paired until the new geometry is ready for its swap.
        PreviewImage.Source = image;
        CommitPendingImageHeader();
        FileMetaText.Text += $"  •  {summary}";
        ShowOnly(ImageView);
        // The new orientation/window can invalidate the old viewport. Fit
        // before the first composition frame, rather than exposing the image
        // at its previous/preferred zoom until a later Loaded callback.
        ImageView.UpdateLayout();
        FitImageToViewport();
        Dispatcher.BeginInvoke(new Action(() => { if (_imageFitMode) FitImageToViewport(); }), DispatcherPriority.Loaded);
    }

    private void ShowTextContent(string text, string summary, bool monospaced = true, bool isTruncated = false)
    {
        PreviewText.Text = text;
        PreviewText.TextWrapping = monospaced ? TextWrapping.NoWrap : TextWrapping.Wrap;
        PreviewText.FontFamily = new FontFamily(monospaced ? "Cascadia Mono,Consolas" : "Segoe UI");
        PreviewText.FontSize = monospaced ? 13.5 : 16;
        PreviewText.ScrollToHome();
        FileMetaText.Text = isTruncated ? $"{PreviewSummary(summary, true)}  •  {FileMetaText.Text}"
            : $"{FileMetaText.Text}  •  {summary}";
        ShowOnly(TextView);
    }

    private async Task LoadTechnicalAsync(string path, CancellationToken token)
    {
        var preview = await TechnicalPreviewService.LoadAsync(path, token);
        token.ThrowIfCancellationRequested();
        ShowTextContent(preview.Text, preview.Summary, isTruncated: preview.IsTruncated);
    }

    private async Task LoadTableAsync(string path, CancellationToken token)
    {
        var table = await TabularPreviewService.LoadAsync(path, token);
        token.ThrowIfCancellationRequested();
        ShowTableContent(table);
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
        if (_nativePdf is null || _previewCancellation is null) return;
        var next = (long)_pdfPageIndex + offset;
        if (next < 0 || next >= _nativePdf.PageCount) return;
        var token = _previewCancellation.Token;
        _pdfPageIndex = (uint)next;
        try { await RenderPdfPageAsync(token); }
        catch (OperationCanceledException) { }
        catch (Exception exception) { if (!token.IsCancellationRequested) ShowError(exception.Message); }
    }

    private void PreviousPdfPageButton_Click(object sender, RoutedEventArgs e) => ChangePdfPage(-1);
    private void NextPdfPageButton_Click(object sender, RoutedEventArgs e) => ChangePdfPage(1);

    private async Task LoadArchiveAsync(string path, CancellationToken token)
    {
        var archive = await ArchivePreviewService.LoadAsync(path, token);
        token.ThrowIfCancellationRequested();
        ShowArchiveContent(archive);
    }

    private async Task LoadOfficeAsync(string path, CancellationToken token)
    {
        var document = await OfficePreviewService.LoadAsync(path, token);
        token.ThrowIfCancellationRequested();
        ShowTextContent(document.Text, document.Summary, isTruncated: document.IsTruncated);
    }

    private static string FormatJson(string text)
    {
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions
        {
            WriteIndented = true
        });
    }

    private static string FormatXml(string text)
    {
        using var stringReader = new StringReader(text);
        var document = SafeXmlDocument.Load(stringReader, 2 * 1024 * 1024, CancellationToken.None,
            LoadOptions.PreserveWhitespace, preserveMarkup: true);
        var declaration = document.Declaration?.ToString();
        var body = document.ToString(SaveOptions.None);
        return string.IsNullOrWhiteSpace(declaration)
            ? body
            : $"{declaration}{Environment.NewLine}{body}";
    }

    private async Task LoadSystemPreviewAsync(string path, CancellationToken token)
    {
        var thumbnail = await IsolatedPreviewWorker.TryGetThumbnailAsync(path, 900, token);
        token.ThrowIfCancellationRequested();
        if (!string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase))
            return;

        if (thumbnail is null)
        {
            await LoadTechnicalAsync(path, token);
            return;
        }

        InfoThumbnail.Source = thumbnail;
        InfoThumbnail.Width = 520;
        InfoThumbnail.Height = 420;
        InfoTitle.Text = Path.GetFileName(path);
        InfoDetails.FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
        InfoDetails.TextAlignment = TextAlignment.Center;
        InfoDetails.Text = "Системный эскиз • нажмите Enter, чтобы открыть файл полностью";
        ShowOnly(InfoView);
    }

    internal void Navigate(NavigationDirection direction)
    {
        NavigateKey(direction, isRepeat: false);
    }

    private void NavigateLocal(NavigationDirection direction)
    {
        var offset = direction is NavigationDirection.Left or NavigationDirection.Up ? -1 : 1;
        var nextIndex = _navigationIndex + offset;
        if (nextIndex < 0 || nextIndex >= _navigationPaths.Count)
            return;

        _navigationIndex = nextIndex;
        _ = ShowPreviewAsync(_navigationPaths[_navigationIndex], rebuildNavigation: false, preserveWindow: IsVisible);
    }

    private async Task NavigateFromExplorerAsync(NavigationDirection direction, int epoch,
        int originGeneration, IntPtr previewWindow)
    {
        try
        {
            if (!IsFollowingSelection || !IsVisible || !IsActive || epoch != _navigationEpoch ||
                originGeneration != ExplorerSelectionService.OriginGeneration ||
                !GlobalKeyboardHook.CanHandlePreviewNavigation()) return;
            // Accessibility providers can be slow. Keep their reads and Shell COM
            // work off the UI thread so repeats, Escape and the hook stay responsive.
            var selectedPath = await ExplorerStaWorker.RunAsync(() =>
                ExplorerSelectionService.TryNavigateFromPreview(direction, previewWindow, originGeneration));
            if (!IsVisible || epoch != _navigationEpoch || originGeneration != ExplorerSelectionService.OriginGeneration) return;
            if (!string.IsNullOrWhiteSpace(selectedPath)) UpdatePreviewFromExplorer(selectedPath);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"QuickPreview navigation: {exception.Message}");
        }
    }


    private static async Task<bool> LooksLikeTextAsync(string path, long length, CancellationToken token)
    {
        if (length == 0) return true;
        var bytes = await BoundedFileReader.ReadAsync(path, 4096, token);
        token.ThrowIfCancellationRequested();
        return bytes.Length == 0 || FormatCatalog.LooksLikeText(bytes, endOfFile: bytes.Length == length);
    }

    private static string DecodeText(byte[] bytes) => FormatCatalog.DecodeText(bytes);

    private void PopulateHeader(string path, PreviewPathInfo info)
    {
        FileNameText.Text = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
        if (info.IsDirectory)
        {
            FileMetaText.Text = "Папка";
            return;
        }

        var type = string.IsNullOrEmpty(Path.GetExtension(path)) ? "Файл" : Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        FileMetaText.Text = $"{type}  •  {FormatFileSize(info.Length)}  •  {info.LastWriteTime:g}";
    }

    private static string FormatFileSize(long bytes)
    {
        string[] units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value.ToString(value >= 10 || unit == 0 ? "0" : "0.0", CultureInfo.CurrentCulture)} {units[unit]}";
    }

    private void ResetViews(bool preserveImage = false)
    {
        ResetBrowserLoadingState();
        ResetRepresentations();
        ShowOnly(preserveImage ? ImageView : LoadingView);
        LoadingView.Opacity = 0;
        DisposeModelPreview();
        ReleaseSpreadsheetDocument();
        if (!string.Equals(Path.GetExtension(_currentPath), ".pdf", StringComparison.OrdinalIgnoreCase)) ReleasePdfDocument();
        else StopPdfSafely();
        StopMedia();
        ResetAudioArtwork();
        if (!preserveImage)
        {
            PreviewImage.Source = null;
            PreviewImage.MaxWidth = double.PositiveInfinity;
            PreviewImage.MaxHeight = double.PositiveInfinity;
            PreviewImage.Width = double.NaN;
            PreviewImage.Height = double.NaN;
            _imageNaturalWidth = 0;
            _imageNaturalHeight = 0;
            _imageZoom = 1;
            _imageFitMode = true;
            EndImagePan();
            ImageZoomText.Text = "100%";
            ImageScrollViewer.ScrollToHorizontalOffset(0);
            ImageScrollViewer.ScrollToVerticalOffset(0);
        }
        PreviewText.Clear();
        PreviewText.TextWrapping = TextWrapping.NoWrap;
        PreviewText.FontFamily = new FontFamily("Cascadia Mono,Consolas");
        PreviewText.FontSize = 13.5;
        _nativePdf = null;
        NativePdfImage.Source = null;
        FolderEntriesList.ItemsSource = null;
        FolderStatusText.Text = string.Empty;
        FolderEmptyText.Text = string.Empty;
        ArchiveEntriesList.ItemsSource = null;
        TableRowsList.ItemsSource = null;
        InfoThumbnail.Source = null;
        InfoThumbnail.Width = 220;
        InfoThumbnail.Height = 220;
        InfoTitle.Text = string.Empty;
        InfoDetails.Text = string.Empty;
        ShowOnly(preserveImage ? ImageView : LoadingView);
    }

    private void ShowOnly(UIElement visible)
    {
        RestorePreparingBrowserView();
        if (visible != LoadingView && !_retainingImageDuringLoad && _currentPath is { } path)
            SetDisplayed(new(path, _currentPathIsDirectory));
        SizePresentedView(visible);
        _visualPreviewView = visible;
        ApplyRepresentationVisibility();
        UpdatePreviewTools();
        if (!ReferenceEquals(visible, LoadingView) && _presentationPending &&
            _previewCancellation is { IsCancellationRequested: false } &&
            !AwaitingExplorerConfirmation)
        {
            _presentationPending = false;
            BringPreviewToFront(_activatePreparedPreview);
        }
    }

    private void PrepareHiddenBrowserView(UIElement view)
    {
        RestorePreparingBrowserView();
        if (_presentationPending)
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

    private void ShowError(string message)
    {
        CommitPendingImageHeader(failed: true);
        PreviewImage.Source = null;
        ErrorText.Text = _hasSourcePreview ? message + "\n\nИсходное содержимое доступно на вкладке «Текст»." : message;
        ShowOnly(ErrorView);
    }

    private void FitWindowToImage(BitmapSource bitmap)
    {
        var area = PreviewWorkArea(out var dpi);
        _imageNaturalWidth = bitmap.PixelWidth / Math.Max(dpi.DpiScaleX, 1);
        _imageNaturalHeight = bitmap.PixelHeight / Math.Max(dpi.DpiScaleY, 1);
        var maxContentWidth = area.Width * 0.9;
        var maxContentHeight = Math.Max(180, area.Height * 0.9 - 108);
        _imageZoom = Math.Min(1, Math.Min(maxContentWidth / _imageNaturalWidth, maxContentHeight / _imageNaturalHeight));
        _imageFitMode = true;
        var contentWidth = _imageNaturalWidth * _imageZoom;
        var contentHeight = _imageNaturalHeight * _imageZoom;

        SizeImageWindow(new System.Windows.Size(contentWidth + 36, contentHeight + 108), area, dpi, maxContentWidth, maxContentHeight);
        FitImageForTargetWindow();
    }

    private void FitImageToViewport()
    {
        if (IsComparingImages) { FitComparison(); return; }
        if (_imageNaturalWidth <= 0 || _imageNaturalHeight <= 0 || ImageView.Visibility != Visibility.Visible)
            return;

        FitImageForTargetWindow();
    }

    private void ApplyImageZoom()
    {
        if (_imageNaturalWidth <= 0 || _imageNaturalHeight <= 0)
            return;

        PreviewImage.Width = Math.Max(1, _imageNaturalWidth * _imageZoom);
        PreviewImage.Height = Math.Max(1, _imageNaturalHeight * _imageZoom);
        // Fit mode has no scrollable content. Do not retain the old image's
        // automatic scrollbar measurements across an orientation/zoom change.
        ImageScrollViewer.HorizontalScrollBarVisibility = _imageFitMode ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        ImageScrollViewer.VerticalScrollBarVisibility = _imageFitMode ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        ImageZoomText.Text = $"{Math.Round(_imageZoom * 100):0}%";
        RenderOptions.SetBitmapScalingMode(PreviewImage, BitmapScalingMode.HighQuality);
    }

    private void SetImageZoom(double zoom, System.Windows.Point? viewportAnchor = null)
    {
        if (IsComparingImages) { SetComparisonZoom(zoom); return; }
        if (_imageNaturalWidth <= 0 || _imageNaturalHeight <= 0)
            return;

        var previousZoom = _imageZoom;
        var anchor = viewportAnchor ?? new System.Windows.Point(ImageScrollViewer.ViewportWidth / 2, ImageScrollViewer.ViewportHeight / 2);
        var horizontalOffset = ImageScrollViewer.HorizontalOffset;
        var verticalOffset = ImageScrollViewer.VerticalOffset;

        _imageZoom = Math.Clamp(zoom, ImageZoomSteps[0], ImageZoomSteps[^1]);
        _imageFitMode = false;
        ApplyImageZoom();
        ImageScrollViewer.UpdateLayout();

        var scaleChange = _imageZoom / Math.Max(previousZoom, ImageZoomSteps[0]);
        ImageScrollViewer.ScrollToHorizontalOffset((horizontalOffset + anchor.X) * scaleChange - anchor.X);
        ImageScrollViewer.ScrollToVerticalOffset((verticalOffset + anchor.Y) * scaleChange - anchor.Y);
    }

    private void ImageScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var factor = Math.Pow(1.15, e.Delta / 120.0);
        SetImageZoom(_imageZoom * factor, e.GetPosition(ImageScrollViewer));
        e.Handled = true;
    }

    private void ImagePanSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ImageScrollViewer.ScrollableWidth <= 0 && ImageScrollViewer.ScrollableHeight <= 0)
            return;

        _imagePanning = true;
        _imagePanStart = e.GetPosition(ImageScrollViewer);
        _imagePanHorizontalOffset = ImageScrollViewer.HorizontalOffset;
        _imagePanVerticalOffset = ImageScrollViewer.VerticalOffset;
        ImagePanSurface.Cursor = System.Windows.Input.Cursors.SizeAll;
        ImagePanSurface.CaptureMouse();
        e.Handled = true;
    }

    private void ImagePanSurface_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_imagePanning || e.LeftButton != MouseButtonState.Pressed)
            return;

        var current = e.GetPosition(ImageScrollViewer);
        ImageScrollViewer.ScrollToHorizontalOffset(_imagePanHorizontalOffset - (current.X - _imagePanStart.X));
        ImageScrollViewer.ScrollToVerticalOffset(_imagePanVerticalOffset - (current.Y - _imagePanStart.Y));
        e.Handled = true;
    }

    private void ImagePanSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_imagePanning)
            return;

        EndImagePan();
        e.Handled = true;
    }

    private void ImagePanSurface_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e) => EndImagePan();

    private void EndImagePan()
    {
        _imagePanning = false;
        if (ImagePanSurface.IsMouseCaptured)
            ImagePanSurface.ReleaseMouseCapture();
        ImagePanSurface.Cursor = System.Windows.Input.Cursors.Arrow;
    }

    private void ImageZoomOutButton_Click(object sender, RoutedEventArgs e)
    {
        var next = ImageZoomSteps.LastOrDefault(step => step < _imageZoom - 0.001);
        SetImageZoom(next > 0 ? next : ImageZoomSteps[0]);
    }

    private void ImageZoomInButton_Click(object sender, RoutedEventArgs e)
    {
        var next = ImageZoomSteps.FirstOrDefault(step => step > _imageZoom + 0.001);
        SetImageZoom(next > 0 ? next : ImageZoomSteps[^1]);
    }

    private void ImageActualSizeButton_Click(object sender, RoutedEventArgs e) => SetImageZoom(1);

    private void ImageFitButton_Click(object sender, RoutedEventArgs e) => FitImageToViewport();

    private void ImageView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_imageFitMode)
            Dispatcher.BeginInvoke(new Action(() => { if (_imageFitMode) FitImageToViewport(); }), DispatcherPriority.Loaded);
    }

    private Rect? _preparedBounds;

    private void ApplyPreviewBounds(Rect bounds)
    {
        if (_presentationPending && !IsVisible)
        {
            _preparedBounds = bounds;
            return;
        }
        if (Math.Abs(Width - bounds.Width) > 0.5) Width = bounds.Width;
        if (Math.Abs(Height - bounds.Height) > 0.5) Height = bounds.Height;
        if (double.IsNaN(Left) || Math.Abs(Left - bounds.Left) > 0.5) Left = bounds.Left;
        if (double.IsNaN(Top) || Math.Abs(Top - bounds.Top) > 0.5) Top = bounds.Top;
    }

    private void OpenCurrent()
    {
        if (_displayed is not { } shown) return;
        if (shown.IsDirectory)
        {
            RevealCurrent();
            return;
        }
        TryShellAction(new ProcessStartInfo(shown.Path) { UseShellExecute = true }, "открыть файл");
    }

    private void RevealCurrent()
    {
        if (_displayed is not { } shown) return;
        if (shown.IsDirectory)
            TryShellAction(new ProcessStartInfo("explorer.exe", $"\"{shown.Path}\"") { UseShellExecute = true }, "показать папку");
        else
            TryShellAction(new ProcessStartInfo("explorer.exe", $"/select,\"{shown.Path}\"") { UseShellExecute = true }, "показать файл в папке");
    }

    private void TryShellAction(ProcessStartInfo startInfo, string action)
    {
        try
        {
            using var process = _launch(startInfo);
            HidePreview();
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or
            IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            StopMedia();
            ShowError($"Не удалось {action}.\n{exception.Message}");
            if (_hasSourcePreview) PreviewTabs.SelectedIndex = 0;
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Handled) return;
        if (e.IsRepeat && (e.Key == Key.F5 || e.Key == Key.Back && !SearchBox.IsKeyboardFocusWithin))
        {
            e.Handled = true;
            return;
        }
        var modifiers = Keyboard.Modifiers;
        var source = e.OriginalSource as DependencyObject;
        if (source is null || source == this) source = Keyboard.FocusedElement as DependencyObject ?? source;
        if (e.Key == Key.Escape)
        {
            CloseSearchOrHide();
            e.Handled = true;
        }
        else if (HandleToolShortcut(e.Key, modifiers, source, e.IsRepeat)) e.Handled = true;
        else if (GlobalKeyboardHook.PreviewControlOwnsKey(e.Key, source)) return;
        else if (modifiers == ModifierKeys.None && (e.Key is Key.Left or Key.Up or Key.Right or Key.Down) && GlobalKeyboardHook.CanHandlePreviewNavigation())
        {
            NavigateKey(e.Key switch
            {
                Key.Left => NavigationDirection.Left,
                Key.Up => NavigationDirection.Up,
                Key.Right => NavigationDirection.Right,
                _ => NavigationDirection.Down
            }, e.IsRepeat);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && modifiers == ModifierKeys.None)
        {
            if (!e.IsRepeat) OpenCurrent();
            e.Handled = true;
        }
        else if (ImageView.Visibility == Visibility.Visible &&
                 (e.Key == Key.Add || e.Key == Key.OemPlus))
        {
            ImageZoomInButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ImageView.Visibility == Visibility.Visible &&
                 (e.Key == Key.Subtract || e.Key == Key.OemMinus))
        {
            ImageZoomOutButton_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (ImageView.Visibility == Visibility.Visible && e.Key == Key.D0 &&
                 Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            FitImageToViewport();
            e.Handled = true;
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        _navigationEpoch++;
        ExplorerSelectionService.CancelPendingNavigation();
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(new Action(() => KeepAboveOriginExplorer()), DispatcherPriority.Input);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => HidePreview();
    private void OpenButton_Click(object sender, RoutedEventArgs e) => OpenCurrent();
    private void RevealButton_Click(object sender, RoutedEventArgs e) => RevealCurrent();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        e.Cancel = true;
        HidePreview();
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);
}
