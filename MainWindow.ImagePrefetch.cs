using System.IO;
using System.Windows;

namespace QuickPreview;

public partial class MainWindow
{
    private CancellationTokenSource? _imagePrefetchCancellation;
    private string? _prefetchLastPath;
    private string? _prefetchDirectory;
    private string[]? _prefetchPaths;
    private long _prefetchSnapshotAt;
    private int? _prefetchStride;
    private bool _prefetchPolicyInitialized;

    private void CancelImagePrefetch()
    {
        var cancellation = _imagePrefetchCancellation;
        _imagePrefetchCancellation = null;
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        PreviewDecodePriority.CancelBackground();
    }

    private void ScheduleImagePrefetch(string path, string kind)
    {
        CancelImagePrefetch();
        if (!_prefetchPolicyInitialized)
        {
            _prefetchPolicyInitialized = true;
            IsVisibleChanged += (_, changed) =>
            {
                if (changed.NewValue is false)
                {
                    CancelImagePrefetch();
                    _prefetchLastPath = _prefetchDirectory = null;
                    _prefetchPaths = null; _prefetchStride = null;
                }
            };
            StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) CancelImagePrefetch(); };
            Closed += (_, _) => CancelImagePrefetch();
        }
        if (!IsFollowingSelection) return;
        var previous = _prefetchLastPath;
        _prefetchLastPath = path;
        if (previous is null || string.Equals(previous, path, StringComparison.OrdinalIgnoreCase) ||
            !IsJpegPrefetchCandidate(path) || !IsJpegPrefetchCandidate(previous) ||
            !string.Equals(Path.GetDirectoryName(previous), Path.GetDirectoryName(path), StringComparison.OrdinalIgnoreCase) ||
            _previewCancellation is null)
        {
            _prefetchStride = null;
            return;
        }
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_previewCancellation.Token);
        _imagePrefetchCancellation = cancellation;
        _ = PrefetchImageAsync(previous, path, kind, cancellation);
    }

    private async Task PrefetchImageAsync(string previous, string current, string kind,
        CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            // One speculative file after a pause. Never run a chain of work or
            // query Shell/Explorer to predict order; learn the observed stride.
            await Task.Delay(250, token);
            if (!CanPrefetch(current)) return;
            var directory = Path.GetDirectoryName(current)!;
            if (_prefetchPaths is null || !string.Equals(directory, _prefetchDirectory, StringComparison.OrdinalIgnoreCase) ||
                Environment.TickCount64 - _prefetchSnapshotAt > 5000)
            {
                var paths = await FolderPreviewService.RunBoundedAsync<string[]?>(workerToken =>
                    ReadPrefetchPaths(directory, workerToken), null, token, waitBudget: TimeSpan.FromMilliseconds(100), path: directory, directory: true);
                token.ThrowIfCancellationRequested();
                if (!CanPrefetch(current) || paths is null) return;
                if (!string.Equals(directory, _prefetchDirectory, StringComparison.OrdinalIgnoreCase)) _prefetchStride = null;
                _prefetchPaths = paths; _prefetchDirectory = directory; _prefetchSnapshotAt = Environment.TickCount64;
            }
            var before = Array.FindIndex(_prefetchPaths, value => string.Equals(value, previous, StringComparison.OrdinalIgnoreCase));
            var index = Array.FindIndex(_prefetchPaths, value => string.Equals(value, current, StringComparison.OrdinalIgnoreCase));
            var stride = index - before;
            if (before < 0 || index < 0 || stride == 0 || Math.Abs(stride) > 128) return;
            var consistent = _prefetchStride == stride;
            _prefetchStride = stride;
            // Require two matching observed moves. This handles a grid stride
            // without treating Down as the next filename or changing selection.
            if (!consistent) return;
            var next = index + stride;
            if (next < 0 || next >= _prefetchPaths.Length || !CanPrefetch(current)) return;
            var candidate = _prefetchPaths[next];
            if (!PreviewDecodePriority.TryRegisterBackground(cancellation)) return;
            var preview = await RustPreviewBackend.TryPrefetchImageAsync(kind, candidate, token);
            token.ThrowIfCancellationRequested();
            // The result is retained only by the bounded source-version cache.
            // Speculation never changes an Image control, header or selection.
            _ = preview;
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException
            or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        { System.Diagnostics.Debug.WriteLine($"QuickPreview prefetch: {error.GetType().Name}"); }
        finally
        {
            PreviewDecodePriority.UnregisterBackground(cancellation);
            if (ReferenceEquals(_imagePrefetchCancellation, cancellation)) _imagePrefetchCancellation = null;
            cancellation.Dispose();
        }
    }

    private bool CanPrefetch(string current) => IsFollowingSelection && IsVisible && WindowState != WindowState.Minimized &&
        !_sourceSelected && ImageView.IsVisible && !_previewLoading &&
        string.Equals(_currentPath, current, StringComparison.OrdinalIgnoreCase);

    private static bool IsJpegPrefetchCandidate(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".jpe" or ".jfif";

    private static string[]? ReadPrefetchPaths(string directory, CancellationToken token)
    {
        if (directory.StartsWith("\\\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(directory)!).DriveType != DriveType.Fixed) return null;
        for (var folder = new DirectoryInfo(directory); folder is not null; folder = folder.Parent)
        {
            token.ThrowIfCancellationRequested();
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0) return null;
        }
        var paths = new List<string>();
        var options = new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.System };
        var scanned = 0;
        foreach (var file in Directory.EnumerateFiles(directory, "*", options))
        {
            token.ThrowIfCancellationRequested();
            if (++scanned > 4096) return null;
            if (IsJpegPrefetchCandidate(file)) paths.Add(file);
        }
        paths.Sort(StringComparer.OrdinalIgnoreCase);
        return paths.ToArray();
    }
}
