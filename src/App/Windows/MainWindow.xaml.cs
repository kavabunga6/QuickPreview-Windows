using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FontFamily = System.Windows.Media.FontFamily;

namespace QuickPreview;

public partial class MainWindow : Window
{
    internal PreviewCoordinator Preview { get; } = new();
    private Func<ProcessStartInfo, Process?> _launch = Process.Start;
    internal bool IsPreviewOpenOrPending => IsVisible || Preview.PresentationPending;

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
            if (IsVisible && !Preview.IsLoading && _visualPreviewView is { } view)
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
        if (!IsFollowingSelection || (string.Equals(Preview.RequestedPath, path, StringComparison.OrdinalIgnoreCase) && !IsComparingImages)) return;
        _ = ShowPreviewAsync(path, rebuildNavigation: false, activateWindow: false, preserveWindow: IsVisible);
    }

    public void HidePreview() => HidePreviewCore(restoreFocus: true);

    internal void HidePreviewWithoutRestoringOriginFocus() => HidePreviewCore(restoreFocus: false);

    private void HidePreviewCore(bool restoreFocus)
    {
        CancelImagePrefetch();
        RenderedPreviewCache.Shared.TrimForHide(Preview.Displayed?.Path);
        DebugCancelPreview();
        ClearPendingImageHeader();
        ResetWindowSizingSession();
        var restoreExplorerFocus = restoreFocus && IsVisible && ExplorerSelectionService.HasOriginWindow;
        Preview.Close();
        _preparedBounds = null;
        LoadingView.Opacity = 0;
        _navigationEpoch++;
        ResetBrowserLoadingState();
        Hide();
        RestorePreparingBrowserView();
        var lastViewer = _browserHosts.FirstOrDefault(host => host.View == _visualPreviewView && host.Active)?.Control;
        ResetRepresentations();
        ReleaseContent();
        PreviewImage.Source = null;
        SetDisplayed(null);
        ResetComparison();
        ResetBrowsingSession();
        ClosePreviewSearch();
        _navigationPaths.Clear();
        _navigationIndex = -1;
        ScheduleIdleCleanup(lastViewer);
        RecordResourceSample("hidden");

        if (restoreExplorerFocus)
            ExplorerSelectionService.RestoreOriginFocus();
        ExplorerSelectionService.ForgetOriginWindow();
    }

    private async Task LoadTextAsync(string path, long length, CancellationToken token)
    {
        var prepared = await TextPreviewService.LoadAsync(path, length, token);
        token.ThrowIfCancellationRequested();
        if (!string.Equals(Preview.RequestedPath, path, StringComparison.OrdinalIgnoreCase)) return;
        PreviewText.Text = prepared.Text;
        PreviewText.ScrollToHome();
        if (!string.IsNullOrWhiteSpace(prepared.Status)) FileMetaText.Text += $"  •  {prepared.Status}";
        ShowOnly(TextView);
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

    private async Task LoadSystemPreviewAsync(string path, CancellationToken token)
    {
        var thumbnail = await IsolatedPreviewWorker.TryGetThumbnailAsync(path, 900, token);
        token.ThrowIfCancellationRequested();
        if (!string.Equals(Preview.RequestedPath, path, StringComparison.OrdinalIgnoreCase))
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

    private void PopulateHeader(string path, PreviewPathInfo info)
    {
        FileNameText.Text = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
        if (info.IsDirectory)
        {
            FileMetaText.Text = "Папка";
            return;
        }

        var type = string.IsNullOrEmpty(Path.GetExtension(path)) ? "Файл" : Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        FileMetaText.Text = $"{type}  •  {FileSize.Format(info.Length)}  •  {info.LastWriteTime:g}";
    }

    private void ResetViews(bool preserveImage = false)
    {
        ResetBrowserLoadingState();
        ResetRepresentations();
        ShowOnly(preserveImage ? ImageView : LoadingView);
        LoadingView.Opacity = 0;
        ReleaseContent();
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
        PreviewText.TextWrapping = TextWrapping.NoWrap;
        PreviewText.FontFamily = new FontFamily("Cascadia Mono,Consolas");
        PreviewText.FontSize = 13.5;
        InfoThumbnail.Width = 220;
        InfoThumbnail.Height = 220;
        InfoTitle.Text = string.Empty;
        InfoDetails.Text = string.Empty;
        UpdatePreviewTools();
    }

    private void ReleaseContent()
    {
        DisposeModelPreview();
        ReleaseSpreadsheetDocument();
        if (string.Equals(Path.GetExtension(Preview.RequestedPath), ".pdf", StringComparison.OrdinalIgnoreCase))
            StopPdfSafely();
        else
            ReleasePdfDocument();
        StopMedia();
        ResetAudioArtwork();
        PreviewText.Clear();
        _nativePdf = null;
        NativePdfImage.Source = null;
        FolderEntriesList.ItemsSource = null;
        FolderStatusText.Text = FolderEmptyText.Text = string.Empty;
        ArchiveEntriesList.ItemsSource = TableRowsList.ItemsSource = null;
        InfoThumbnail.Source = null;
    }

    private void ShowOnly(UIElement visible)
    {
        RestorePreparingBrowserView();
        if (visible != LoadingView && !_retainingImageDuringLoad && Preview.RequestedPath is { } path)
            SetDisplayed(new(path, Preview.IsDirectory));
        SizePresentedView(visible);
        _visualPreviewView = visible;
        ApplyRepresentationVisibility();
        UpdatePreviewTools();
        if (visible != LoadingView && Preview.TryPresent())
            BringPreviewToFront(Preview.ActivateWindow);
    }

    private void ShowError(string message)
    {
        CommitPendingImageHeader(failed: true);
        PreviewImage.Source = null;
        ErrorText.Text = _hasSourcePreview ? message + "\n\nИсходное содержимое доступно на вкладке «Текст»." : message;
        ShowOnly(ErrorView);
    }

    private void OpenCurrent()
    {
        if (Preview.Displayed is not { } shown) return;
        if (shown.IsDirectory)
        {
            RevealCurrent();
            return;
        }
        TryShellAction(new ProcessStartInfo(shown.Path) { UseShellExecute = true }, "открыть файл");
    }

    private void RevealCurrent()
    {
        if (Preview.Displayed is not { } shown) return;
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
}
