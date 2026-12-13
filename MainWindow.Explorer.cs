using System.Windows.Input;
using System.Windows.Interop;

namespace QuickPreview;

public partial class MainWindow
{
    internal bool AwaitingExplorerConfirmation { get; private set; }
    private Action? _preparedMedia;

    internal Task PrepareExplorerPreviewAsync(ExplorerSelection files)
    {
        _navigationEpoch++;
        return LoadRequestAsync(files.Path, rebuildNavigation: true, activateWindow: false, preserveWindow: false,
            preferSource: false, comparisonPath: files.OtherPath, confirmExplorer: true);
    }

    internal bool PresentExplorerPreview(ExplorerSelection files)
    {
        if (!AwaitingExplorerConfirmation || _previewCancellation is not { IsCancellationRequested: false } ||
            _visualPreviewView is null || _visualPreviewView == LoadingView ||
            !string.Equals(files.Path, _currentPath, StringComparison.OrdinalIgnoreCase)) return false;
        _presentationPending = false;
        AwaitingExplorerConfirmation = false;
        _previewLoading = false;
        LoadingView.Opacity = 0;
        var play = _preparedMedia;
        _preparedMedia = null;
        var request = _previewCancellation;
        BringPreviewToFront(_activatePreparedPreview);
        if (!IsVisible || !ReferenceEquals(request, _previewCancellation) || request.IsCancellationRequested) return false;
        if (play is not null && _hasActiveMedia && _visualPreviewView != ErrorView) PlayPreparedMedia(play);
        DebugCompletePreview(failed: _visualPreviewView == ErrorView);
        KeepAboveOriginExplorer();
        QueueBrowserResourceUpdate();
        return true;
    }

    private void PlayPreparedMedia(Action play)
    {
        if (AwaitingExplorerConfirmation) { _preparedMedia = play; return; }
        play();
        StartMediaTimer();
    }

    private readonly ExplorerNavigationQueue _navigationQueue = new();
    internal int NavigationQueueDepth => _navigationQueue.Depth;
#if DEBUG
    internal int PeakNavigationQueueDepth { get; private set; }
#endif

    internal void NavigateKey(NavigationDirection direction, bool isRepeat)
    {
        if (!IsFollowingSelection) return;
        if (!ExplorerSelectionService.HasOriginWindow)
        {
            NavigateLocal(direction);
            return;
        }

        var epoch = _navigationEpoch;
        var generation = ExplorerSelectionService.OriginGeneration;
        var window = new WindowInteropHelper(this).Handle;
        _navigationTail = _navigationQueue.Enqueue(_navigationTail, direction, isRepeat,
            () => NavigateFromExplorerAsync(direction, epoch, generation, window));
#if DEBUG
        PeakNavigationQueueDepth = Math.Max(PeakNavigationQueueDepth, NavigationQueueDepth);
#endif
    }

    internal void NavigationReleased(NavigationDirection direction) => _navigationQueue.Release(direction);

    private void OnNavigationReleased(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is Key.Left or Key.Up or Key.Right or Key.Down)
            NavigationReleased((NavigationDirection)KeyInterop.VirtualKeyFromKey(e.Key));
    }
}
