using System.Windows.Threading;
using WpfDispatcher = System.Windows.Threading.Dispatcher;

namespace QuickPreview;

/// <summary>Serializes Explorer commands on a background STA and bounds passive selection reads.</summary>
internal static class ExplorerStaWorker
{
    private static readonly Lazy<Task<WpfDispatcher>> WorkerDispatcher = new(CreateDispatcher);
    private static readonly Lazy<Task<WpfDispatcher>> RecoveryDispatcher = new(CreateDispatcher);
    private static int _shutdown;
    private static int _primaryBusy, _recoveryBusy;

    // Passive selection reads only. A timeout does not abort an executing COM
    // call. Keep its slot until it really exits, and allow at most one spare
    // STA for a subsequent read. Never queue another poll behind a stuck one.
    internal static async Task<T> ReadSelectionAsync<T>(Func<T> read, TimeSpan budget)
    {
        var primary = Interlocked.CompareExchange(ref _primaryBusy, 1, 0) == 0;
        if (!primary && Interlocked.CompareExchange(ref _recoveryBusy, 1, 0) != 0)
            throw new TimeoutException("Explorer selection is busy.");
        using var deadline = new CancellationTokenSource(budget);
        var token = deadline.Token;
        async Task<T> Probe()
        {
            try
            {
                if (Volatile.Read(ref _shutdown) != 0) throw new OperationCanceledException();
                var dispatcher = await (primary ? WorkerDispatcher : RecoveryDispatcher).Value.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (dispatcher.HasShutdownStarted || Volatile.Read(ref _shutdown) != 0) throw new OperationCanceledException();
                return await dispatcher.InvokeAsync(read, DispatcherPriority.Background, token).Task.ConfigureAwait(false);
            }
            finally
            {
                if (primary) Volatile.Write(ref _primaryBusy, 0);
                else Volatile.Write(ref _recoveryBusy, 0);
            }
        }
        var task = Probe();
        try { return await task.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = task.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw new TimeoutException("Explorer selection timed out.");
        }
    }

    internal static Task<WpfDispatcher> Dispatcher => WorkerDispatcher.Value;

    internal static async Task<T> RunAsync<T>(Func<T> action, DispatcherPriority priority = DispatcherPriority.Normal,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref _shutdown) != 0) throw new OperationCanceledException("Explorer worker is shutting down.");
        var dispatcher = await WorkerDispatcher.Value.ConfigureAwait(false);
        if (Volatile.Read(ref _shutdown) != 0 || dispatcher.HasShutdownStarted)
            throw new OperationCanceledException("Explorer worker is shutting down.");
        // Navigation uses Normal priority. Selection polling uses Background so
        // a queued poll never overtakes pending keyboard navigation.
        return await dispatcher.InvokeAsync(action, priority, token).Task.ConfigureAwait(false);
    }

    internal static void Shutdown()
    {
        if (Interlocked.Exchange(ref _shutdown, 1) != 0) return;
        Stop(WorkerDispatcher);
        Stop(RecoveryDispatcher);
    }

    private static void Stop(Lazy<Task<WpfDispatcher>> worker)
    {
        if (!worker.IsValueCreated) return;
        _ = worker.Value.ContinueWith(task =>
        {
            if (task.Status == TaskStatus.RanToCompletion && !task.Result.HasShutdownStarted)
                task.Result.BeginInvokeShutdown(DispatcherPriority.Send);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static Task<WpfDispatcher> CreateDispatcher()
    {
        var ready = new TaskCompletionSource<WpfDispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ready.TrySetResult(WpfDispatcher.CurrentDispatcher);
                WpfDispatcher.Run();
            }
            catch (Exception exception) { ready.TrySetException(exception); }
        }) { IsBackground = true, Name = "QuickPreview Explorer" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }
}
