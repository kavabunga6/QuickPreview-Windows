using System.Windows;
using System.Windows.Controls;

namespace QuickPreview;

public partial class MainWindow
{
    private UIElement? _visualPreviewView;
    private bool _hasSourcePreview;
    private bool _sourceSelected;
    private bool _sourceLoaded;
    private bool _updatingPreviewTabs;
    private int _representationGeneration;
    private Task? _sourceProbeTask;
    private Task? _sourceLoadTask;

    private async Task ConfigureRepresentationsAsync(string path, CancellationToken token, bool preferSource)
    {
        if (_currentPathIsDirectory || !SourcePreviewService.IsCandidate(path)) return;
        var generation = _representationGeneration;
        // Optional source probing is independent of the primary preview. A late
        // reply from a previous file must never enable or switch this one's tabs.
        bool available;
        try { available = await SourcePreviewService.CanShowAsync(path, token); }
        catch (OperationCanceledException) { return; }
        catch (Exception error)
        {
            System.Diagnostics.Debug.WriteLine($"Source probe unavailable ({error.GetType().Name})");
            return;
        }
        if (!available || token.IsCancellationRequested || generation != _representationGeneration ||
            !string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase)) return;
        _hasSourcePreview = true;
        RepresentationBar.IsEnabled = true;
        if (preferSource) PreviewTabs.SelectedIndex = 1;
    }

    private void ResetRepresentations()
    {
        _representationGeneration++;
        _hasSourcePreview = false;
        _sourceSelected = false;
        _sourceLoaded = false;
        _sourceProbeTask = null;
        _sourceLoadTask = null;
        _visualPreviewView = null;
        _updatingPreviewTabs = true;
        PreviewTabs.SelectedIndex = 0;
        _updatingPreviewTabs = false;
        RepresentationBar.IsEnabled = false;
        RepresentationBar.Visibility = Visibility.Visible;
        SourceView.Visibility = Visibility.Collapsed;
        SourcePreviewText.Clear();
        SourceStatusText.Text = string.Empty;
    }

    private void PreviewTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || _updatingPreviewTabs || !ReferenceEquals(e.Source, PreviewTabs)) return;
        ClosePreviewSearch();
        _sourceSelected = _hasSourcePreview && PreviewTabs.SelectedIndex == 1;
        if (_sourceSelected) SizeOrdinaryWindow();
        ApplyRepresentationVisibility();
        if (_sourceSelected && !_sourceLoaded && _sourceLoadTask is null &&
            _currentPath is { } path && _previewCancellation is { } cancellation)
        {
            var loading = LoadSourcePreviewAsync(path, cancellation.Token, _representationGeneration);
            _sourceLoadTask = loading.IsCompleted ? null : loading;
        }
    }

    private async Task LoadSourcePreviewAsync(string path, CancellationToken token, int generation)
    {
        SourceStatusText.Text = "Загружаем исходный текст…";
        try
        {
            var native = await RustPreviewBackend.TryTextAsync("source", path, token);
            var source = native is null ? await SourcePreviewService.LoadAsync(path, token) :
                new SourcePreviewResult(native.Text, native.Summary, native.IsTruncated);
            token.ThrowIfCancellationRequested();
            if (generation != _representationGeneration) return;
            SourcePreviewText.Text = source.Text;
            SourcePreviewText.ScrollToHome();
            SourceStatusText.Text = source.IsTruncated && !source.Summary.Contains("первые", StringComparison.OrdinalIgnoreCase)
                ? source.Summary + " · Показана часть исходного текста" : source.Summary;
            _sourceLoaded = true;
            if (_sourceSelected) RefreshPreviewSearch();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (generation == _representationGeneration && !token.IsCancellationRequested)
                SourceStatusText.Text = $"Не удалось прочитать исходный текст. {exception.Message}";
        }
        finally
        {
            if (generation == _representationGeneration) _sourceLoadTask = null;
        }
    }

    private void ApplyRepresentationVisibility()
    {
        var visible = _sourceSelected ? SourceView : _visualPreviewView ?? LoadingView;
        foreach (var view in new[] { LoadingView, ImageView, TextView, SourceView, PdfView, NativePdfView, ModelView,
                     TableView, SpreadsheetView, FontView, ArchiveView, FolderView, VideoView, AudioView, InfoView, ErrorView })
            view.Visibility = ReferenceEquals(view, visible) || ReferenceEquals(view, _preparingBrowserView)
                ? Visibility.Visible : Visibility.Collapsed;
        QueueBrowserResourceUpdate();
    }
}
