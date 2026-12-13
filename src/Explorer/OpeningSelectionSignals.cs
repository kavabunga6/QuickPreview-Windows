namespace QuickPreview;

/// <summary>UI-thread coordinator for the hidden preparation of the first frame.</summary>
internal sealed class OpeningSelectionSignals
{
    private TaskCompletionSource<bool>? _signal;
    private int _revision;

    internal void Notify()
    {
        _revision++;
        _signal?.TrySetResult(true);
    }

    internal async Task PrepareLatestAsync(ExplorerSelection initial, Func<bool> current,
        Func<ExplorerSelection, Task> prepare, Func<Task<ExplorerSelection?>> read,
        Action<ExplorerSelection> present)
    {
        var candidate = initial;
        var loading = prepare(candidate);
        long lastRead = 0;
        var observed = _revision;
        while (current())
        {
            if (!loading.IsCompleted)
            {
                // A notification wakes the first check early. Ignore duplicate
                // signals until the usual 120 ms polling budget allows a read.
                var remaining = Math.Clamp(120 - (Environment.TickCount64 - lastRead), 0, 120);
                if (remaining > 0) await Task.WhenAny(loading, Task.Delay((int)remaining));
                else if (lastRead == 0 && observed == _revision)
                {
                    _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    try { await Task.WhenAny(loading, _signal.Task, Task.Delay(120)); }
                    finally { _signal = null; }
                    if (!loading.IsCompleted && observed != _revision)
                        await Task.WhenAny(loading, Task.Delay(20));
                }
            }
            if (!current()) return;
            var readyBeforeRead = loading.IsCompleted;
            if (readyBeforeRead) await loading;
            observed = _revision;
            lastRead = Environment.TickCount64;
            var selected = await read();
            if (!current()) return;
            if (observed != _revision)
            {
                // Selection moved during the RPC. Never publish that result,
                // even if the old decode finished concurrently.
                await Task.Delay(120);
                continue;
            }
            if (selected is null) return;
            if (!candidate.SameFiles(selected))
            {
                candidate = selected;
                // Starting a replacement cancels the previous preview token.
                // Its late completion cannot invoke present on this coordinator.
                loading = prepare(candidate);
                continue;
            }
            if (readyBeforeRead)
            {
                present(candidate);
                return;
            }
            // If preparation finished during the read, do one final read AFTER
            // preparation. Do not equate an earlier poll with confirmation.
        }
    }
}
