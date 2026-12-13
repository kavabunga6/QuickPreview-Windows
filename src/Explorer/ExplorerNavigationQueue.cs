namespace QuickPreview;

/// <summary>UI thread only. Keep distinct physical presses, but never build a
/// chain of auto-repeats while a slow Shell view is resolving one move.</summary>
internal sealed class ExplorerNavigationQueue
{
    private readonly Queue<Func<Task>> _presses = new();
    private NavigationDirection? _held;
    private Func<Task>? _repeat;
    private bool _draining;
    private bool _executing;
    internal int Depth => _presses.Count + (_executing ? 1 : 0) + (_repeat is null ? 0 : 1);

    internal Task Enqueue(Task previous, NavigationDirection direction, bool repeat, Func<Task> move)
    {
        if (!repeat)
        {
            _held = direction;
            _repeat = null;
            _presses.Enqueue(move);
        }
        else if (_held == direction)
            _repeat = move;
        else return previous;
        return _draining ? previous : DrainAsync(previous);
    }

    internal void Release(NavigationDirection direction)
    {
        if (_held != direction) return;
        _held = null;
        _repeat = null;
    }

    internal void Clear()
    {
        _held = null;
        _repeat = null;
        _presses.Clear();
    }

    private async Task DrainAsync(Task previous)
    {
        _draining = true;
        try
        {
            try { await previous; } catch (OperationCanceledException) { }
            while (_presses.Count > 0 || _repeat is not null)
            {
                if (!_presses.TryDequeue(out var move)) { move = _repeat!; _repeat = null; }
                _executing = true;
                try { await move(); }
                finally { _executing = false; }
            }
        }
        finally { _draining = false; }
    }
}
