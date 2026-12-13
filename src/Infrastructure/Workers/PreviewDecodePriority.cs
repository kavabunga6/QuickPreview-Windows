namespace QuickPreview;

/// <summary>Speculative decoding never queues ahead of a requested preview.</summary>
internal static class PreviewDecodePriority
{
    private static readonly object Sync = new();
    private static CancellationTokenSource? _background;
    private static int _foreground;
    internal static bool HasForeground { get { lock (Sync) return _foreground > 0; } }

    internal static IDisposable EnterForeground()
    {
        CancellationTokenSource? previous;
        lock (Sync)
        {
            _foreground++;
            previous = _background;
            _background = null;
        }
        Cancel(previous);
        return new ForegroundScope();
    }

    internal static bool TryRegisterBackground(CancellationTokenSource cancellation)
    {
        CancellationTokenSource? previous;
        lock (Sync)
        {
            if (_foreground > 0) return false;
            previous = _background;
            _background = cancellation;
        }
        Cancel(previous);
        return true;
    }

    internal static void UnregisterBackground(CancellationTokenSource cancellation)
    {
        lock (Sync) if (ReferenceEquals(_background, cancellation)) _background = null;
    }

    internal static void CancelBackground()
    {
        CancellationTokenSource? previous;
        lock (Sync) { previous = _background; _background = null; }
        Cancel(previous);
    }

    private static void Cancel(CancellationTokenSource? previous)
    {
        // A callback can synchronously wake a decoder. Never run one under Sync.
        try { previous?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private sealed class ForegroundScope : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (Sync) _foreground--;
        }
    }
}
