using System.IO;
using System.Windows;

namespace QuickPreview;

public partial class MainWindow
{
    private CancellationTokenSource? _imagePrefetchCancellation;
    private string? _prefetchTarget;
    private Task<RenderedPreview?>? _prefetchDecode;
    private long? _prefetchRequestInterval;

    private void SelectPrefetchTarget(string path)
    {
        // ShouldCoalescePreview will replace _lastNavigationAt with this
        // request's start. Measure gestures here, not the gap between decodes.
        _prefetchRequestInterval = _lastNavigationAt is { } previous
            ? Environment.TickCount64 - previous : null;
        if (_prefetchDecode is { IsCompleted: false } &&
            string.Equals(path, _prefetchTarget, StringComparison.OrdinalIgnoreCase)) return;
        CancelImagePrefetch();
    }

    private async Task AwaitMatchingPrefetchAsync(string path, CancellationToken token)
    {
        if (_imagePrefetchCancellation is not { } owner ||
            _prefetchDecode is not { IsCompleted: false } pending ||
            !string.Equals(path, _prefetchTarget, StringComparison.OrdinalIgnoreCase)) return;
        // Let the already-running decode finish for the actual selection. Only a
        // fresh file version check in TryImageAsync may supply its cached pixels.
#if DEBUG
        if (DecodeTiming.Current.Value is { } timing)
        {
            timing.Joined = true;
            timing.Stage = "предзагрузка";
        }
#endif
        try { await JoinPrefetchAsync(pending, owner.Token, token); }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException or IOException or
            UnauthorizedAccessException or NotSupportedException or InvalidOperationException or
            System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        { token.ThrowIfCancellationRequested(); }
        token.ThrowIfCancellationRequested();
        if (ReferenceEquals(pending, _prefetchDecode)) CancelImagePrefetch();
    }

    private static async Task JoinPrefetchAsync(Task pending, CancellationToken budget, CancellationToken selection)
    {
        // The worker already has a deadline measured from its original launch.
        // Do not restart a slow but healthy decode when it becomes foreground.
        using var joined = CancellationTokenSource.CreateLinkedTokenSource(budget, selection);
        await pending.WaitAsync(joined.Token).ConfigureAwait(false);
    }

    private static int PrefetchDelayMs(long? interval, long elapsed, bool hasStride)
    {
        // Keep the full after-frame quiet period during key repeat. Otherwise
        // credit time already spent decoding, always yielding past the UI load.
        if (interval is < 250) return 250;
        if (hasStride && interval is >= 300) return 16;
        return (int)Math.Clamp(150 - elapsed, 16L, 150L);
    }

    private static int PredictPrefetchIndex(int before, int index, int count, ref int? observedStride)
    {
        var stride = index - before;
        if (before < 0 || index < 0 || stride == 0 || Math.Abs(stride) > 128)
        {
            observedStride = null;
            return -1;
        }
        // A grid step can span a whole row. Require two matching observations,
        // including after a reversal or an interrupted observation.
        var consistent = observedStride == stride;
        observedStride = stride;
        var next = index + stride;
        return consistent && next >= 0 && next < count ? next : -1;
    }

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
        _prefetchTarget = null;
        _prefetchDecode = null;
        try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        PreviewDecodePriority.CancelBackground();
    }

    private void ScheduleImagePrefetch(string path, string kind)
    {
        if (!string.Equals(path, _currentPath, StringComparison.OrdinalIgnoreCase) ||
            _previewCancellation is not { IsCancellationRequested: false }) return;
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
            !string.Equals(Path.GetDirectoryName(previous), Path.GetDirectoryName(path), StringComparison.OrdinalIgnoreCase))
        {
            _prefetchStride = null;
            return;
        }
        // This request can become the next foreground selection. Its lifetime
        // is managed explicitly on selection, hide, minimize, pin, and close.
        var cancellation = new CancellationTokenSource();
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
            var priorStride = _prefetchStride;
            _prefetchStride = null;
            var elapsed = _lastNavigationAt is { } start ? Environment.TickCount64 - start : 0;
            await Task.Delay(PrefetchDelayMs(_prefetchRequestInterval, elapsed, priorStride.HasValue), token);
            token.ThrowIfCancellationRequested();
            if (!CanPrefetch(current)) return;
            var directory = Path.GetDirectoryName(current)!;
            if (_prefetchPaths is null || !string.Equals(directory, _prefetchDirectory, StringComparison.OrdinalIgnoreCase) ||
                Environment.TickCount64 - _prefetchSnapshotAt > 5000)
            {
                var paths = await FolderPreviewService.RunBoundedAsync<string[]?>(workerToken =>
                    ReadPrefetchPaths(directory, workerToken), null, token, waitBudget: TimeSpan.FromMilliseconds(100), path: directory, directory: true);
                token.ThrowIfCancellationRequested();
                if (!CanPrefetch(current) || paths is null) return;
                if (!string.Equals(directory, _prefetchDirectory, StringComparison.OrdinalIgnoreCase)) priorStride = null;
                _prefetchPaths = paths; _prefetchDirectory = directory; _prefetchSnapshotAt = Environment.TickCount64;
            }
            var before = Array.FindIndex(_prefetchPaths, value => string.Equals(value, previous, StringComparison.OrdinalIgnoreCase));
            var index = Array.FindIndex(_prefetchPaths, value => string.Equals(value, current, StringComparison.OrdinalIgnoreCase));
            var next = PredictPrefetchIndex(before, index, _prefetchPaths.Length, ref priorStride);
            _prefetchStride = priorStride;
            if (next < 0 || !CanPrefetch(current)) return;
            var candidate = _prefetchPaths[next];
            if (!PreviewDecodePriority.TryRegisterBackground(cancellation)) return;
            cancellation.CancelAfter(TimeSpan.FromMilliseconds(1200));
            _prefetchTarget = candidate;
            _prefetchDecode = RustPreviewBackend.TryPrefetchImageAsync(kind, candidate, token);
            var preview = await _prefetchDecode;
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
            if (ReferenceEquals(_imagePrefetchCancellation, cancellation))
            {
                _imagePrefetchCancellation = null;
                _prefetchTarget = null;
                _prefetchDecode = null;
            }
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
