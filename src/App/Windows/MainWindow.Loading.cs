using System.IO;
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

    private Task ShowPreviewAsync(string path, bool rebuildNavigation, bool activateWindow = true,
        bool preserveWindow = false, bool preferSource = false) =>
        LoadRequestAsync(path, rebuildNavigation, activateWindow, preserveWindow, preferSource, null,
            confirmExplorer: preserveWindow && Preview.WaitingForExplorer);

    private async Task LoadRequestAsync(string path, bool rebuildNavigation, bool activateWindow,
        bool preserveWindow, bool preferSource, string? comparisonPath, bool confirmExplorer = false)
    {
        _media.CancelPending();
        SelectPrefetchTarget(path);
        ClosePreviewSearch();
        if (rebuildNavigation) ResetBrowsingSession();
        ResetComparison();
        CancelIdleCleanup();
        PreviewCaches.Trim();
        var retainImage = preserveWindow && IsVisible && ImageView.IsVisible &&
            PreviewImage.Source is not null && !_sourceSelected && IsOrdinaryRasterPreview(path);
        if (!retainImage) SetDisplayed(null);
        PinFileButton.IsEnabled = false;
        RefreshFileButton.IsEnabled = false;
        var token = Preview.Begin(path, !IsVisible, activateWindow, confirmExplorer);
        if (!Preview.IsCurrent(token)) return;
        ClearPendingImageHeader();
        _retainingImageDuringLoad = retainImage;
        if (!preserveWindow) ResetWindowSizingSession();
        _preferSourceWindow = preferSource;
        _preparedBounds = null;
        DebugBeginPreview(path, token);
        if (rebuildNavigation) RecordResourceSample("opening");
        try
        {
            var coalescePreview = Preview.ShouldCoalesce(path, preserveWindow, Environment.TickCount64);
            ResetViews(preserveImage: retainImage);
            if (IsVisible && !Preview.PresentationPending && WindowState != WindowState.Minimized)
                _ = ShowLoadingHintWhenSlowAsync(token);
            if (Preview.PresentationPending)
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
            var pathInfo = await Preview.ReadMetadataAsync(path, token);
            token.ThrowIfCancellationRequested();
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
                Preview.Cancel();
                return;
            }
            if (comparisonPath is null || pathInfo.IsDirectory ||
                !await TryCompareImagesAsync(path, comparisonPath, token))
                await LoadPreviewAsync(path, pathInfo, token);
            token.ThrowIfCancellationRequested();
            if (!Preview.WaitingForExplorer) DebugCompletePreview();
            KeepAboveOriginExplorer();
        }
        catch (Exception exception)
        {
            if (!Preview.IsCurrent(token)) return;

            // Cancellation of *this request* was checked above. A renderer
            // that cancels on its own (e.g. a browser crash) is a visible failure.
            ShowError($"Не удалось открыть предпросмотр.\n{exception.Message}");
            if (!Preview.WaitingForExplorer) DebugCompletePreview(failed: true);
            KeepAboveOriginExplorer();
        }
        finally
        {
            if (Preview.Finish(token))
            {
                LoadingView.Opacity = 0;
                if (Preview.PresentationPending && !IsVisible) HidePreviewWithoutRestoringOriginFocus();
            }
            QueueBrowserResourceUpdate();
        }
    }

    private async Task LoadPreviewAsync(string path, PreviewPathInfo pathInfo, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var route = PreviewRouter.Select(path, pathInfo.IsDirectory);
        if (route.RustKind is "native-image" or "image")
        {
            // No intermediate result object between the rendered cache and WPF.
            await AwaitMatchingPrefetchAsync(path, token);
            var preview = await RustPreviewBackend.TryImageAsync(route.RustKind, path, token);
            token.ThrowIfCancellationRequested();
            if (preview is not null)
            {
                ShowBitmap(preview.Image, preview.Summary);
                ScheduleImagePrefetch(path, route.RustKind);
                return;
            }
        }
        else if (route.Fallback is PreviewKind.Technical or PreviewKind.Document or PreviewKind.Office ||
                 route.RustKind == "text")
        {
            var content = await PreviewLoader.TryLoadTextAsync(route, path, token);
            token.ThrowIfCancellationRequested();
            if (content is not null)
            {
                ShowTextContent(content.Text, content.Summary,
                    route.RustKind is "text" or "technical" || content.IsMonospaced, content.IsTruncated);
                return;
            }
        }

        var handler = route.ProbeText && await TextPreviewService.LooksLikeTextAsync(path, pathInfo.Length, token)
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
                var files = await PreviewLoader.TryModelFilesAsync(route, path, token);
                token.ThrowIfCancellationRequested();
                await LoadModelAsync(path, token, files);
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
            case PreviewKind.Table:
                var table = await PreviewLoader.LoadTableAsync(route, path, token);
                token.ThrowIfCancellationRequested();
                ShowTableContent(table);
                break;
            case PreviewKind.Archive:
                var archive = await PreviewLoader.LoadArchiveAsync(route, path, token);
                token.ThrowIfCancellationRequested();
                ShowArchiveContent(archive);
                break;
            case PreviewKind.Spreadsheet:
                var workbook = await PreviewLoader.TryWorkbookAsync(route, path, token);
                token.ThrowIfCancellationRequested();
                await LoadSpreadsheetAsync(path, token, workbook);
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
}
