using System.IO;

namespace QuickPreview;

internal sealed record DisplayedFile(string Path, bool IsDirectory);

// Owned by the UI dispatcher. The requested file can be ahead of the visible
// one while a photo is loading. Commands always target the displayed file.
internal sealed class PreviewCoordinator
{
    private CancellationTokenSource? _active;
    private long? _lastNavigation;

    internal CancellationToken? Token => _active?.Token;
    internal string? RequestedPath { get; private set; }
    internal bool IsDirectory { get; private set; }
    internal bool IsLoading { get; private set; }
    internal bool WaitingForExplorer { get; private set; }
    internal bool PresentationPending { get; private set; }
    internal bool ActivateWindow { get; private set; }
    internal DisplayedFile? Displayed { get; set; }
    internal long? NavigationInterval { get; private set; }
    internal long ElapsedSinceNavigation => _lastNavigation is { } start ? Environment.TickCount64 - start : 0;

    internal CancellationToken Begin(string path, bool hidden, bool activateWindow, bool confirmExplorer)
    {
        var previous = _active;
        _active = new CancellationTokenSource();
        var token = _active.Token;
        RequestedPath = path;
        IsDirectory = false;
        IsLoading = true;
        WaitingForExplorer = confirmExplorer;
        PresentationPending = hidden;
        ActivateWindow = activateWindow;
        // Mark the new owner before cancellation can resume the old request.
        previous?.Cancel();
        previous?.Dispose();
        return token;
    }

    internal bool IsCurrent(CancellationToken token) => !token.IsCancellationRequested && Token == token;

    internal bool ShouldCoalesce(string path, bool navigating, long now)
    {
        NavigationInterval = _lastNavigation is { } previous ? now - previous : null;
        _lastNavigation = navigating ? now : null;
        return navigating && NavigationInterval is < 150 && !PreviewCaches.HasCandidate(path);
    }

    internal async Task<PreviewPathInfo> ReadMetadataAsync(string path, CancellationToken token)
    {
        var info = await FolderPreviewService.ReadPathInfoAsync(path, token);
        token.ThrowIfCancellationRequested();
        if (info is null) throw new IOException("Свойства файла временно недоступны. Откройте его в Проводнике.");
        if (!info.Exists) throw new FileNotFoundException("Файл больше не существует.", path);
        IsDirectory = info.IsDirectory;
        return info;
    }

    internal bool TryPresent()
    {
        if (!PresentationPending || WaitingForExplorer || _active is not { IsCancellationRequested: false }) return false;
        PresentationPending = false;
        return true;
    }

    internal bool Confirm(string path)
    {
        if (!WaitingForExplorer || IsLoading || _active is not { IsCancellationRequested: false } ||
            !string.Equals(path, RequestedPath, StringComparison.OrdinalIgnoreCase)) return false;
        WaitingForExplorer = false;
        PresentationPending = false;
        return true;
    }

    internal bool Finish(CancellationToken token)
    {
        if (Token != token) return false;
        IsLoading = false;
        return !WaitingForExplorer;
    }

    internal void Cancel() => _active?.Cancel();

    internal void Close()
    {
        var previous = _active;
        _active = null;
        IsLoading = WaitingForExplorer = PresentationPending = false;
        RequestedPath = null;
        IsDirectory = false;
        Displayed = null;
        _lastNavigation = NavigationInterval = null;
        previous?.Cancel();
        previous?.Dispose();
    }
}
