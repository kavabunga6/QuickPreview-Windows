using System.Runtime.InteropServices;

namespace QuickPreview;

/// <summary>A pending WinEvent unhook owns the exact handle and roots its
/// delegate until Windows confirms removal. Access only on the owning thread.</summary>
internal sealed class ExplorerHookRetry
{
    private readonly Func<IntPtr, bool> _unhook;
    private readonly int _owner = Environment.CurrentManagedThreadId;
    private IntPtr _handle;
    private Delegate? _callback;
    private bool _inProgress;

    internal ExplorerHookRetry(Func<IntPtr, bool> unhook) => _unhook = unhook;
    internal bool Pending => _handle != IntPtr.Zero;
    internal int Error { get; private set; }

    internal bool Remove(IntPtr handle, Delegate callback)
    {
        VerifyAccess();
        if (Pending) throw new InvalidOperationException("A previous WinEvent hook is still awaiting removal.");
        _handle = handle;
        _callback = callback;
        return Retry();
    }

    internal bool Retry()
    {
        VerifyAccess();
        if (!Pending || _inProgress) return false;
        _inProgress = true;
        try
        {
            if (!_unhook(_handle))
            {
                Error = Marshal.GetLastWin32Error();
                return false;
            }
            GC.KeepAlive(_callback);
            _handle = IntPtr.Zero;
            _callback = null;
            Error = 0;
            return true;
        }
        finally { _inProgress = false; }
    }

    private void VerifyAccess()
    {
        if (_owner != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("A WinEvent hook must be removed on its installing thread.");
    }
}
