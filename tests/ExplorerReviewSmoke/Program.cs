using System.Windows.Controls;
using System.Windows.Input;
using QuickPreview;

internal static class Program
{
    private static int _checks;

    [STAThread]
    private static void Main()
    {
        CheckRouting();
        CheckShellSelection();
        CheckHookRecovery();
        CheckNavigationAsync().GetAwaiter().GetResult();
        CheckOpeningAsync().GetAwaiter().GetResult();
        CheckStalledSelectionAsync().GetAwaiter().GetResult();
        Console.WriteLine($"PASS: {_checks} Explorer review checks without activation, keyboard injection or Shell COM.");
    }

    private static async Task CheckStalledSelectionAsync()
    {
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        try
        {
            await ExplorerStaWorker.Dispatcher;
            var first = ExplorerStaWorker.ReadSelectionAsync(() =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(4));
                return "old";
            }, TimeSpan.FromMilliseconds(200));
            Check(entered.Wait(TimeSpan.FromSeconds(2)), "slow read started");
            try { await first; throw new Exception("Stalled selection did not time out"); }
            catch (TimeoutException) { Check(true, "expired result discarded"); }
            var latest = await ExplorerStaWorker.ReadSelectionAsync(() => "latest", TimeSpan.FromSeconds(2));
            Check(latest == "latest", "a blocked selection cannot starve the next one");
        }
        finally { release.Set(); ExplorerStaWorker.Shutdown(); }
    }

    private static void CheckRouting()
    {
        var caption = new TextBlock { Text = "Close" };
        _ = new Button { Content = caption };
        var row = new ListViewItem();
        var table = new ListView();
        table.Items.Add(row);
        var text = new TextBox { IsReadOnly = true };
        foreach (var key in new[] { Key.Down, Key.Right, Key.Space, Key.Enter })
        {
            foreach (var control in new System.Windows.DependencyObject[]
                { caption, row, table, text, new Slider(), new TabItem(), new TabControl() })
                Check(ExplorerKeyRouting.PreviewControlOwnsKey(key, control), $"{control.GetType().Name} keeps {key}");
            Check(!ExplorerKeyRouting.PreviewControlOwnsKey(key, new Border()), $"surface accepts {key}");
        }
        Check(!ExplorerKeyRouting.PreviewControlOwnsKey(Key.Add, caption), "zoom buttons preserve zoom shortcuts");
        Check(ExplorerKeyRouting.PreviewControlOwnsKey(Key.OemPlus, text), "text owns printable shortcuts");
        var names = new[] { "", "ShellTabWindowClass", "SHELLDLL_DefView", "DirectUIHWND", "DirectUIHWND",
            "SysTreeView32", "Edit", "SysListView32", "ShellTabWindowClass" };
        var parents = new[] { 0, 0, 1, 2, 1, 1, 2, 2, 0 };
        bool InView(int focus, int tab) => ExplorerKeyRouting.InFileView(new(focus), new(tab),
            w => names[w.ToInt32()], w => new IntPtr(parents[w.ToInt32()]));
        Check(InView(3, 1), "modern Explorer file view");
        Check(InView(7, 2), "desktop icon view");
        Check(!InView(3, 8), "another tab");
        Check(!InView(4, 1), "command bar");
        Check(!InView(5, 1), "folder tree");
        Check(!InView(6, 1), "rename");
    }

    private static void CheckShellSelection()
    {
        Check(ExplorerSelectionService.IsSelected(0, 0x11), "selected focus even beyond item 256");
        Check(!ExplorerSelectionService.IsSelected(0, 0x10), "focused alone is not selected");
        Check(!ExplorerSelectionService.IsSelected(1, 0x11), "non-success selection state");
        Check(!ExplorerSelectionService.IsSelected(-1, 0x11), "failed selection state");
        var pair = new ExplorerSelection("a.jpg", "b.jpg", null);
        Check(pair.SameFiles(new("A.jpg", "b.jpg", null)), "case-insensitive comparison");
        Check(!pair.SameFiles(new("a.jpg", null, null)), "deselecting B exits comparison");
    }

    private static void CheckHookRecovery()
    {
        var handle = new IntPtr(456);
        var retries = 0;
        var retry = new ExplorerHookRetry(h =>
        {
            if (h != handle) throw new InvalidOperationException("Wrong hook");
            System.Runtime.InteropServices.Marshal.SetLastPInvokeError(6);
            return ++retries > 2;
        });
        Check(!retry.Remove(handle, new Action(() => { })) && retry.Pending && retry.Error == 6,
            "a failed hook removal keeps its handle and error");
        var wrongThread = Task.Run(() =>
        {
            try { retry.Retry(); return false; } catch (InvalidOperationException) { return true; }
        }).GetAwaiter().GetResult();
        Check(wrongThread && retries == 1, "wrong thread cannot unhook");
        Check(!retry.Retry() && retry.Pending, "repeated failure is retained");
        Check(retry.Retry() && !retry.Pending && retry.Error == 0, "successful retry releases hook");
        Check(!retry.Retry() && retries == 3, "no extra unhook");
    }

    private static async Task CheckNavigationAsync()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new ExplorerNavigationQueue();
        var moves = new List<int>();
        Task Move(int n) { moves.Add(n); return Task.CompletedTask; }
        var tail = queue.Enqueue(Task.CompletedTask, NavigationDirection.Down, false, () => gate.Task);
        for (var i = 0; i < 500; i++)
            tail = queue.Enqueue(tail, NavigationDirection.Down, true, () => Move(1));
        Check(queue.Depth == 2, "one active move plus one auto-repeat");
        queue.Release(NavigationDirection.Down);
        Check(queue.Depth == 1, "key-up drops the pending repeat");
        tail = queue.Enqueue(tail, NavigationDirection.Down, false, () => Move(2));
        tail = queue.Enqueue(tail, NavigationDirection.Down, true, () => Move(3));
        tail = queue.Enqueue(tail, NavigationDirection.Right, false, () => Move(4));
        tail = queue.Enqueue(tail, NavigationDirection.Down, true, () => Move(5));
        queue.Release(NavigationDirection.Right);
        gate.SetResult(true);
        await tail.WaitAsync(TimeSpan.FromSeconds(2));
        Check(moves.SequenceEqual(new[] { 2, 4 }), "discrete taps retained, stale repeats discarded on direction change");
        Check(queue.Depth == 0, "queue empty after drain");
    }

    private static async Task CheckOpeningAsync()
    {
        var signals = new OpeningSelectionSignals();
        var a = new ExplorerSelection("A.step", null, null);
        var b = new ExplorerSelection("B.3mf", null, null);
        var c = new ExplorerSelection("C.png", null, null);
        var lateA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new Queue<ExplorerSelection?>(new[] { b, c, c });
        var prepared = new List<string>();
        var shown = new List<string>();
        Task Prepare(ExplorerSelection files)
        {
            prepared.Add(files.Path);
            return files == a ? lateA.Task : files == b ? lateB.Task : Task.CompletedTask;
        }
        var opening = signals.PrepareLatestAsync(a, () => true, Prepare, () => Task.FromResult(reads.Dequeue()),
            files => shown.Add(files.Path));
        signals.Notify();
        await opening.WaitAsync(TimeSpan.FromSeconds(2));
        lateB.SetResult(true);
        lateA.SetResult(true);
        Check(prepared.SequenceEqual(new[] { a.Path, b.Path, c.Path }), "hidden candidate follows changes");
        Check(shown.SequenceEqual(new[] { c.Path }) && reads.Count == 0, "only confirmed C may appear");
        shown.Clear();
        await signals.PrepareLatestAsync(c, () => true, Prepare, () => Task.FromResult<ExplorerSelection?>(null),
            files => shown.Add(files.Path));
        Check(shown.Count == 0, "deselection suppresses first presentation");
        var readCount = 0;
        await signals.PrepareLatestAsync(c, () => true, Prepare, () =>
        {
            if (++readCount == 1) signals.Notify();
            return Task.FromResult<ExplorerSelection?>(readCount == 1 ? c : b);
        }, files => shown.Add(files.Path));
        Check(shown.SequenceEqual(new[] { b.Path }) && readCount == 3,
            "a stale confirmation cannot reveal the wrong file after a concurrent selection event");
    }

    private static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException(label);
        _checks++;
    }
}
