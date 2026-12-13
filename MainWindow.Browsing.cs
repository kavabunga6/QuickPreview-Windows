using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ListViewItem = System.Windows.Controls.ListViewItem;
using System.Windows.Threading;
using Browser = Microsoft.Web.WebView2.Wpf.WebView2CompositionControl;

namespace QuickPreview;

public partial class MainWindow
{
    private sealed record FolderPosition(string Directory, string Name, string Filter);
    private FolderPosition? _parentFolder;
    private bool _pinned;
    private bool _refreshing;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan BrowserLifetime = TimeSpan.FromMinutes(5);
    private readonly DispatcherTimer _cacheIdleTimer = new() { Interval = CacheLifetime };
    private readonly DispatcherTimer _browserIdleTimer = new() { Interval = BrowserLifetime };
    private Browser? _idleBrowser;
    internal bool IsFollowingSelection => !_pinned && _parentFolder is null;

    private void InitializePreviewTools()
    {
        _searchDelay.Tick += (_, _) => RefreshPreviewSearch();
        _cacheIdleTimer.Tick += (_, _) => TrimIdleResources();
        _browserIdleTimer.Tick += (_, _) => ReleaseIdleResources();
        Closed += (_, _) => CancelIdleCleanup();
        PreviewTabs.SelectionChanged += (_, _) => UpdatePreviewTools();
        RecordResourceSample("startup");
    }

    private void CancelIdleCleanup()
    {
        _cacheIdleTimer.Stop();
        _browserIdleTimer.Stop();
        _idleBrowser = null;
    }

    private void ScheduleIdleCleanup(Browser? lastViewer)
    {
        CancelIdleCleanup();
        _cacheIdleTimer.Start();
        if (lastViewer?.Parent is null) return;
        _idleBrowser = lastViewer;
        _browserIdleTimer.Start();
        // A preview can be cancelled before the window ever becomes visible.
        // In that case IsVisibleChanged cannot request suspension for us.
        QueueBrowserResourceUpdate();
    }

    private bool CanRetainBrowser()
    {
        if (_idleBrowser is null || UnderMemoryPressure()) return false;
        try
        {
            return _idleBrowser.CoreWebView2 is { IsSuspended: true, Source: "about:blank" };
        }
        catch (Exception error) when (IsBrowserFailure(error) || error is NotImplementedException)
        {
            return false;
        }
    }

    private void TrimIdleResources()
    {
        _cacheIdleTimer.Stop();
        if (IsPreviewOpenOrPending || _previewLoading || Dispatcher.HasShutdownStarted) return;
        if (!CanRetainBrowser())
        {
            ReleaseIdleResources();
            return;
        }

        // All documents were closed on hide. Retain at most one suspended,
        // blank controller until the longer timer expires.
        CleanupIdleResources(_idleBrowser);
    }

    private void ReleaseIdleResources()
    {
        CancelIdleCleanup();
        if (IsPreviewOpenOrPending || _previewLoading || Dispatcher.HasShutdownStarted) return;
        CleanupIdleResources(null);
    }

    private void CleanupIdleResources(Browser? keep)
    {
        var browserActive = _webEnvironmentTask is not null || ModelWebView.Parent is not null ||
            PdfWebView.Parent is not null || SpreadsheetWebView.Parent is not null || VideoWebView.Parent is not null;
        var releaseNativeMemory = RenderedPreviewCache.Shared.Bytes >= 16L * 1024 * 1024 || browserActive;
        TrimCachesIfNeeded(idle: true);
        if (browserActive)
        {
            if (keep is null) DetachBudgetEnvironment();
            if (keep != ModelWebView) ReplaceBrowser(ModelWebView);
            if (keep != PdfWebView) ReplaceBrowser(PdfWebView);
            if (keep != SpreadsheetWebView) ReplaceBrowser(SpreadsheetWebView);
            if (keep != VideoWebView) ReplaceBrowser(VideoWebView);
            if (keep is null) _webEnvironmentTask = null;
        }
        // InteropBitmap owns native views after their section handles close.
        // On an idle tray process no new allocation may trigger their finalizers.
        // Never block on finalization, compact the heap or collect while browsing.
        if (releaseNativeMemory)
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
        RecordResourceSample("idle");
    }

    private static bool UnderMemoryPressure()
    {
        var memory = GC.GetGCMemoryInfo();
        return memory.HighMemoryLoadThresholdBytes > 0 &&
            memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes * 0.9;
    }

    private static void TrimCachesIfNeeded(bool idle = false)
    {
        if (!idle && !UnderMemoryPressure()) return;
        RenderedPreviewCache.Shared.Clear();
        NativePayloadCache.Shared.Clear();
    }

    private void ResetBrowsingSession()
    {
        _parentFolder = null;
        _pinned = false;
        UpdatePreviewTools();
    }

    private void SetDisplayed(DisplayedFile? file)
    {
        _displayed = file;
        OpenFileButton.IsEnabled = RevealInFolderButton.IsEnabled = file is not null;
    }

    private void UpdatePreviewTools()
    {
        var ready = _displayed is not null && !_retainingImageDuringLoad;
        RefreshFileButton.IsEnabled = ready && !IsComparingImages && !_refreshing;
        PinFileButton.IsEnabled = ready && _parentFolder is null;
        PinFileButton.Content = _pinned ? "\uE77A" : "\uE718";
        PinFileButton.ToolTip = _pinned ? "Следовать за выделением (Ctrl+P)" : "Закрепить файл (Ctrl+P)";
        PinFileButton.SetResourceReference(ForegroundProperty, _pinned ? "AccentBrush" : "TextPrimaryBrush");
        SearchFileButton.IsEnabled = SearchText is not null || SearchList is not null;
        var browse = _parentFolder is not null || (_visualPreviewView == FolderView && FolderEntriesList.SelectedItem is FolderPreviewRow { IsDirectory: false });
        BrowseButton.Content = _parentFolder is null ? "Просмотреть" : "Назад";
        BrowseButton.ToolTip = _parentFolder is null ? "Показать вложенный файл (Enter)" : "Вернуться к папке (Backspace)";
        BrowseButton.Visibility = browse ? Visibility.Visible : Visibility.Collapsed;
        ShortcutHint.Visibility = browse ? Visibility.Collapsed : Visibility.Visible;
        ShortcutHint.Text = _pinned ? "Закреплено   ·   Ctrl+P  открепить" : IsComparingImages
            ? "1 / 2 / 3   ·   A / B / рядом" : "Стрелки   ·   Space / Esc";
    }

    private void TogglePin()
    {
        if (!PinFileButton.IsEnabled) return;
        _pinned = !_pinned;
        _navigationEpoch++;
        ExplorerSelectionService.CancelPendingNavigation();
        CancelImagePrefetch();
        UpdatePreviewTools();
    }

    private void PinFile_Click(object sender, RoutedEventArgs e) => TogglePin();
    private void RefreshFile_Click(object sender, RoutedEventArgs e) => _ = RefreshFileAsync();

    private async Task RefreshFileAsync()
    {
        if (_refreshing || _previewLoading || !RefreshFileButton.IsEnabled || _displayed is not { } shown) return;
        var previous = _previewCancellation;
        var source = _sourceSelected;
        var text = SearchText;
        var horizontal = text?.HorizontalOffset ?? ImageScrollViewer.HorizontalOffset;
        var vertical = text?.VerticalOffset ?? ImageScrollViewer.VerticalOffset;
        var zoom = _imageZoom;
        var manualZoom = !_imageFitMode && _visualPreviewView == ImageView && !_sourceSelected;
        _refreshing = true;
        UpdatePreviewTools();
        try
        {
            string? camera = null;
            if (_visualPreviewView == ModelView && _modelSession is not null && !_sourceSelected)
            {
                try
                {
                    camera = await ModelWebView.CoreWebView2.ExecuteScriptAsync("window.quickPreviewModel?.captureCamera()")
                        .WaitAsync(TimeSpan.FromMilliseconds(500));
                }
                catch (Exception error) when (IsBrowserFailure(error)) { }
            }
            if (!ReferenceEquals(previous, _previewCancellation) || previous is not { IsCancellationRequested: false }) return;
            RenderedPreviewCache.Shared.Invalidate(shown.Path);
            NativePayloadCache.Shared.Invalidate(shown.Path);
            var loading = ShowPreviewAsync(shown.Path, false, false, true, source);
            var request = _previewCancellation;
            await loading;
            if (request is null || request.IsCancellationRequested || !ReferenceEquals(request, _previewCancellation)) return;
            var token = request.Token;
            if (source && _sourceProbeTask is { } probe) await probe;
            if (token.IsCancellationRequested) return;
            if (source && _sourceLoadTask is { } sourceTask) await sourceTask;
            if (token.IsCancellationRequested) return;
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            if (token.IsCancellationRequested) return;
            if (text is not null && SearchText == text)
            {
                text.ScrollToHorizontalOffset(horizontal);
                text.ScrollToVerticalOffset(vertical);
            }
            else if (manualZoom && _visualPreviewView == ImageView && !_sourceSelected)
            {
                SetImageZoom(zoom);
                ImageScrollViewer.ScrollToHorizontalOffset(horizontal);
                ImageScrollViewer.ScrollToVerticalOffset(vertical);
            }
            else if (camera is { Length: > 4 and < 2048 } && _visualPreviewView == ModelView && !_sourceSelected)
            {
                using var saved = JsonDocument.Parse(camera);
                var value = JsonSerializer.Serialize(saved.RootElement);
                await ModelWebView.CoreWebView2.ExecuteScriptAsync($"window.quickPreviewModel?.restoreCamera({value})")
                    .WaitAsync(TimeSpan.FromMilliseconds(500), token);
            }
        }
        catch (Exception error) when (IsBrowserFailure(error) || error is OperationCanceledException or JsonException)
        { System.Diagnostics.Debug.WriteLine($"Refresh: {error.GetType().Name}"); }
        finally { _refreshing = false; UpdatePreviewTools(); }
    }

    private void FolderSelection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (IsInitialized) UpdatePreviewTools();
    }

    private void Folder_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(FolderEntriesList, source) is ListViewItem { IsSelected: true })
            _ = BrowseSelectedAsync();
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_parentFolder is not null) _ = ReturnToFolderAsync();
        else _ = BrowseSelectedAsync();
    }

    private static bool IsSafeFolderChild(string folder, string name, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) || name.Contains(':') ||
            name is "." or ".." || Path.GetExtension(name).ToLowerInvariant() is
                ".lnk" or ".url" or ".website" or ".pif" or ".scf" or ".appref-ms" or ".library-ms") return false;
        token.ThrowIfCancellationRequested();
        var child = Path.Combine(folder, name);
        var attributes = File.GetAttributes(child);
        return (attributes & (FileAttributes.Directory | FileAttributes.Offline | FileAttributes.ReparsePoint)) == 0 &&
            !ModelPreviewService.HasReparsePoint(child);
    }

    private async Task BrowseSelectedAsync()
    {
        if (_displayed is not { IsDirectory: true } parent || _parentFolder is not null ||
            FolderEntriesList.SelectedItem is not FolderPreviewRow { IsDirectory: false } row ||
            _previewCancellation is not { } operation) return;
        var token = operation.Token;
        try
        {
            var allowed = await FolderPreviewService.RunBoundedAsync(
                worker => IsSafeFolderChild(parent.Path, row.Name, worker), false, token, path: parent.Path);
            if (token.IsCancellationRequested || !ReferenceEquals(row, FolderEntriesList.SelectedItem)) return;
            if (!allowed)
            {
                FolderStatusText.Text = "Предпросмотр недоступен для ссылок и недоступных файлов.";
                return;
            }
            _parentFolder = new(parent.Path, row.Name, SearchBox.Text);
            _navigationEpoch++;
            ExplorerSelectionService.CancelPendingNavigation();
            await ShowPreviewAsync(Path.Combine(parent.Path, row.Name), false, false, true);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { if (!token.IsCancellationRequested) FolderStatusText.Text = "Не удалось прочитать вложенный файл."; }
    }

    private async Task ReturnToFolderAsync()
    {
        if (_parentFolder is not { } parent) return;
        _parentFolder = null;
        var loading = ShowPreviewAsync(parent.Directory, false, false, true);
        var request = _previewCancellation;
        await loading;
        if (!ReferenceEquals(request, _previewCancellation) || _visualPreviewView != FolderView || _displayed is null) return;
        if (parent.Filter.Length > 0)
        {
            OpenPreviewSearch();
            SearchBox.Text = parent.Filter;
            RefreshPreviewSearch();
        }
        var target = FolderEntriesList.Items.OfType<FolderPreviewRow>().FirstOrDefault(row => row.Name == parent.Name);
        if (target is null) return;
        FolderEntriesList.SelectedItem = target;
        FolderEntriesList.ScrollIntoView(target);
        FolderEntriesList.UpdateLayout();
        if (IsActive && FolderEntriesList.ItemContainerGenerator.ContainerFromItem(target) is ListViewItem item) item.Focus();
    }
}
