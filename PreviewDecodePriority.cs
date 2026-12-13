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
        lock (Sync)
        {
            _foreground++;
            CancelBackgroundCore();
            return new ForegroundScope();
        }
    }

    internal static bool TryRegisterBackground(CancellationTokenSource cancellation)
    {
        lock (Sync)
        {
            if (_foreground > 0) return false;
            CancelBackgroundCore();
            _background = cancellation;
            return true;
        }
    }

    internal static void UnregisterBackground(CancellationTokenSource cancellation)
    {
        lock (Sync) if (ReferenceEquals(_background, cancellation)) _background = null;
    }

    internal static void CancelBackground() { lock (Sync) CancelBackgroundCore(); }
    private static void CancelBackgroundCore()
    {
        var previous = _background; _background = null;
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
