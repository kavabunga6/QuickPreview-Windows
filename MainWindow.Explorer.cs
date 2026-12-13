using System.Windows.Input;
using System.Windows.Interop;

namespace QuickPreview;

public partial class MainWindow
{
    internal Task PrepareExplorerPreviewAsync(ExplorerSelection files)
    {
        _navigationEpoch++;
        return LoadRequestAsync(files.Path, rebuildNavigation: true, activateWindow: false, preserveWindow: false,
            preferSource: false, comparisonPath: files.OtherPath, confirmExplorer: true);
    }

    internal bool PresentExplorerPreview(ExplorerSelection files)
    {
        if (_visualPreviewView is null || _visualPreviewView == LoadingView ||
            !Preview.Confirm(files.Path) || Preview.Token is not { } token) return false;
        LoadingView.Opacity = 0;
        BringPreviewToFront(Preview.ActivateWindow);
        if (!IsVisible || !Preview.IsCurrent(token)) return false;
        if (_visualPreviewView != ErrorView) _media.StartPending();
        DebugCompletePreview(failed: _visualPreviewView == ErrorView);
        KeepAboveOriginExplorer();
        QueueBrowserResourceUpdate();
        return true;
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
