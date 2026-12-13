using System.Reflection;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using QuickPreview;

internal static class Program
{
    private const BindingFlags Methods = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly List<string> Checks = new();
    private static readonly string Output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../artifacts"));

    [STAThread]
    private static int Main(string[] args)
    {
        Directory.CreateDirectory(Output);
        App? app = null; MainWindow? window = null;
        try
        {
            app = new App(); app.InitializeComponent();
            var startup = typeof(App).GetMethod("App_OnStartup", Methods)!;
            app.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), app, startup);
            VerifySelectionSchedule(app);
            window = new MainWindow(); app.MainWindow = window;
            VerifyNavigationDebounce(window);
            if (args.Contains("--explorer", StringComparer.Ordinal)) VerifyPassiveExplorerWake(app, window);
            WriteResult(true, null);
            Console.WriteLine($"Selection latency: {Checks.Count} checks; errors=0");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error); WriteResult(false, error.ToString()); return 1;
        }
        finally
        {
            if (window is not null)
                typeof(MainWindow).GetMethod("StopOriginLifetimeMonitoring", Methods)!.Invoke(window, null);
            if (app is not null && !app.Dispatcher.HasShutdownStarted) app.Shutdown();
        }
    }

    private static void VerifyPassiveExplorerWake(App app, MainWindow preview)
    {
        Exception? failure = null;
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                var fixture = Path.Combine(Output, "fixtures", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(fixture);
                var a = Path.Combine(fixture, "a-original.txt"); var b = Path.Combine(fixture, "b-original.txt");
                File.WriteAllText(a, "Original synthetic selection A."); File.WriteAllText(b, "Original synthetic selection B.");
                using var explorer = await PhotoExplorerSession.OpenAsync(app, preview, fixture);
                Reset(app);
                explorer.Select(a); explorer.TogglePreview();
                try
                {
                    await WaitAsync(() => preview.IsVisible && string.Equals(CurrentPath(preview), a, StringComparison.OrdinalIgnoreCase) &&
                        !Read<bool>(app, "_selectionReadInFlight"), "first owned preview");
                }
                catch (Exception error)
                {
                    throw new InvalidOperationException($"Owned opening: visible={preview.IsVisible}, path={CurrentPath(preview)}, " +
                        $"opening={Read<bool>(app, "_openingPreview")}, requested={Read<bool>(app, "_openRequested")}, " +
                        $"shutting={Read<bool>(app, "_shuttingDown")}, inflight={Read<bool>(app, "_selectionReadInFlight")}, " +
                        $"meta={((System.Windows.Controls.TextBlock)preview.FindName("FileMetaText")).Text}, " +
                        $"error={((System.Windows.Controls.TextBlock)preview.FindName("ErrorText")).Text}", error);
                }
                await Task.Delay(150);
                // Disable only this fixture's event hook and timer. The manual
                // low-level callback below must be the sole wake source.
                var fixtureHook = typeof(PhotoExplorerSession).GetField("_hook", Methods)!;
                var eventHook = (IntPtr)fixtureHook.GetValue(explorer)!;
                if (eventHook != IntPtr.Zero)
                {
                    if (!UnhookWinEvent(eventHook)) throw new InvalidOperationException("Could not disable the fixture's own WinEvent hook.");
                    fixtureHook.SetValue(explorer, IntPtr.Zero);
                }
                var poll = Read<DispatcherTimer>(app, "_selectionTimer"); var wake = Read<DispatcherTimer>(app, "_selectionWakeTimer");
                poll.Stop(); wake.Stop();
                await WaitAsync(() => !Read<bool>(app, "_selectionReadInFlight"), "prior fallback read");
                Reset(app);
                var clock = Read<Stopwatch>(app, "_selectionClock"); var beforeRead = clock.ElapsedMilliseconds;
                Write(app, "_lastSelectionReadAt", beforeRead); Write(app, "_nextSelectionReadAt", beforeRead + 60000);

                var hookType = typeof(App).Assembly.GetType("QuickPreview.GlobalKeyboardHook", true)!;
                using var hook = (IDisposable)Activator.CreateInstance(hookType)!;
                var observed = 0;
                Action<IntPtr, int, long> handler = (frame, generation, timestamp) =>
                {
                    observed++;
                    typeof(App).GetMethod("WakeAfterExplorerNavigation", Methods)!.Invoke(app, new object[] { frame, generation, timestamp });
                };
                hookType.GetEvent("ExplorerNavigationObserved", Methods)!.GetAddMethod(true)!.Invoke(hook, new object[] { handler });
                explorer.Select(b, notify: false);
                var requested = Stopwatch.StartNew();
                Check(Key(hookType, hook, 0x28, true) == IntPtr.Zero, "An Explorer arrow is passed through rather than swallowed.");
                await WaitAsync(() => Read<long>(app, "_lastSelectionReadAt") > beforeRead, "passive arrow starts selection read");
                var wakeMs = requested.Elapsed.TotalMilliseconds;
                Check(wakeMs < 100, $"A passive arrow bypasses fallback cooldown with no WinEvent (read start {wakeMs:F1}ms).");
                await WaitAsync(() => string.Equals(CurrentPath(preview), b, StringComparison.OrdinalIgnoreCase) &&
                    !Read<bool>(app, "_selectionReadInFlight"), "passive arrow's actual selected path");
                Check(observed == 1, "One passive arrow delivers one dispatcher wake.");
                Check(Key(hookType, hook, 0x28, false) == IntPtr.Zero, "The Explorer arrow's key-up also passes through.");
                Check(((HashSet<uint>)hookType.GetField("_consumedKeys", Methods)!.GetValue(hook)!).Count == 0,
                    "Passive observation adds no Explorer arrow to the consumed-key set.");
                explorer.AssertPreviewState(); Check(true, "Explorer keeps its foreground and native selection; preview remains above it.");

                var readsBeforeBurst = Read<long>(app, "_lastSelectionReadAt"); var observedBeforeBurst = observed;
                for (var index = 0; index < 100; index++) Key(hookType, hook, 0x28, true);
                await WaitAsync(() => observed > observedBeforeBurst, "coalesced passive notification burst");
                Check(observed == observedBeforeBurst + 1, "A queued passive-arrow burst produces one dispatcher wake rather than a hundred.");
                await WaitAsync(() => Read<long>(app, "_lastSelectionReadAt") > readsBeforeBurst && !Read<bool>(app, "_selectionReadInFlight"), "one burst selection read");
                var lastBurstRead = Read<long>(app, "_lastSelectionReadAt"); await Task.Delay(160);
                Check(Read<long>(app, "_lastSelectionReadAt") == lastBurstRead, "The coalesced burst leaves no hidden extra polling work.");

                Write(app, "_selectionEventPending", false);
                var service = typeof(App).Assembly.GetType("QuickPreview.ExplorerSelectionService", true)!;
                var generation = (int)service.GetProperty("OriginGeneration", Methods)!.GetValue(null)!;
                typeof(App).GetMethod("WakeAfterExplorerNavigation", Methods)!.Invoke(app,
                    new object[] { explorer.Handle, unchecked(generation - 1), Stopwatch.GetTimestamp() });
                Check(!Read<bool>(app, "_selectionEventPending"), "A passive notification from an obsolete origin generation is ignored.");
                preview.HidePreview(); var hiddenObserved = observed;
                Key(hookType, hook, 0x28, true); await Task.Delay(50);
                Check(observed == hiddenObserved, "A hidden preview never observes Explorer arrows or wakes a selection read.");
                Check(File.ReadAllText(a) == "Original synthetic selection A." && File.ReadAllText(b) == "Original synthetic selection B.",
                    "The owned Explorer path changes no generated source data.");
            }
            catch (Exception error) { failure = error; }
            finally { preview.HidePreview(); app.Shutdown(); Dispatcher.ExitAllFrames(); }
        }));
        Dispatcher.Run();
        if (failure is not null) throw failure;
    }

    private static string? CurrentPath(MainWindow window) => (string?)typeof(MainWindow).GetField("_currentPath", Methods)!.GetValue(window);
    private static IntPtr Key(Type type, object hook, uint key, bool down)
    {
        var buffer = Marshal.AllocHGlobal(Marshal.SizeOf<KeyboardData>());
        try
        {
            Marshal.StructureToPtr(new KeyboardData { Key = key, Time = unchecked((uint)Environment.TickCount) }, buffer, false);
            return (IntPtr)type.GetMethod("HookCallback", Methods)!.Invoke(hook,
                new object[] { 0, new IntPtr(down ? 0x0100 : 0x0101), buffer })!;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    private static async Task WaitAsync(Func<bool> ready, string phase)
    {
        var clock = Stopwatch.StartNew();
        while (!ready()) { if (clock.ElapsedMilliseconds > 15000) throw new TimeoutException(phase); await Task.Delay(2); }
    }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardData
    { internal uint Key, Scan, Flags, Time; internal UIntPtr Extra; }
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);

    private static void VerifySelectionSchedule(App app)
    {
        Reset(app);
        Begin(app, 1000); Finish(app, 1001);
        Queue(app, 1005);
        var firstDue = Read<long>(app, "_nextSelectionReadAt");
        Check(firstDue - 1005 <= 24 && firstDue >= 1005,
            "A new event bypasses the recently completed fallback read's 120ms cooldown.");
        for (var duplicate = 1; duplicate <= 19; duplicate++) Queue(app, 1005 + duplicate);
        Check(Read<long>(app, "_nextSelectionReadAt") == firstDue,
            "Duplicate notifications from one gesture cannot postpone its first selection read.");
        Check(Read<bool>(app, "_selectionEventPending"), "A coalesced event remains pending until a read starts.");
        Begin(app, firstDue);
        Check(!Read<bool>(app, "_selectionEventPending") && Read<bool>(app, "_selectionReadInFlight"),
            "Starting a read consumes the event and keeps the single-flight state.");
        Queue(app, firstDue + 1);
        var burstDue = Read<long>(app, "_nextSelectionReadAt");
        Finish(app, firstDue + 5);
        Check(Read<long>(app, "_nextSelectionReadAt") == burstDue,
            "Completing an in-flight read preserves an already pending event's deadline.");
        Check(burstDue - firstDue >= 120,
            "Notifications during a read retain the existing held-arrow RPC budget.");

        Reset(app);
        Begin(app, 2000);
        Queue(app, 2001);
        var pendingDuringFallback = Read<long>(app, "_nextSelectionReadAt");
        Finish(app, 2002);
        Check(Read<long>(app, "_nextSelectionReadAt") == pendingDuringFallback && pendingDuringFallback < 2100,
            "A fallback completing after a new event cannot overwrite the fast event deadline.");

        Reset(app);
        var burstStarts = new List<long>(); var completesAt = -1L;
        for (var now = 0L; now < 1000; now++)
        {
            Queue(app, now);
            if (Read<bool>(app, "_selectionReadInFlight") && now >= completesAt) Finish(app, now);
            if (!Read<bool>(app, "_selectionReadInFlight") && Read<bool>(app, "_selectionEventPending") &&
                now >= Read<long>(app, "_nextSelectionReadAt"))
            {
                Begin(app, now); burstStarts.Add(now); completesAt = now + 5;
            }
        }
        Check(burstStarts.Count is >= 1 and <= 9,
            "A thousand notifications schedule at most nine event reads in one second.");
        Check(burstStarts.Zip(burstStarts.Skip(1), (a, b) => b - a).All(interval => interval >= 120),
            "A sustained event storm cannot raise the previous steady COM-read rate.");
        Check(burstStarts[0] <= 24, "The bounded event storm still starts with a fast first read.");

        Reset(app); Write(app, "_lastSelectionChangeAt", -1000L);
        var idleReads = 0;
        for (var now = 0L; now < 5000; now += 120)
        {
            if (now < Read<long>(app, "_nextSelectionReadAt")) continue;
            Begin(app, now); Finish(app, now + 1); idleReads++;
        }
        Check(idleReads is >= 10 and <= 15,
            "Without events the existing idle polling budget remains bounded over five seconds.");
        Check(!Read<bool>(app, "_selectionEventPending") && Read<long?>(app, "_lastSelectionEventReadAt") is null,
            "Fallback polls cannot manufacture event work or hold the event cooldown.");
    }

    private static void VerifyNavigationDebounce(MainWindow window)
    {
        var cacheType = typeof(App).Assembly.GetType("QuickPreview.RenderedPreviewCache", true)!;
        cacheType.GetMethod("Clear", Methods)!.Invoke(cacheType.GetField("Shared", Methods)!.GetValue(null), null);
        var method = typeof(MainWindow).GetMethod("ShouldCoalescePreview", Methods)!;
        var last = typeof(MainWindow).GetField("_lastNavigationAt", Methods)!;
        foreach (var extension in new[] { "png", "jpg", "pdf", "zip", "7z", "step", "3mf", "obj", "xlsx", "docx", "txt", "svg" })
        {
            var path = Path.Combine(Output, "synthetic-selection." + extension);
            last.SetValue(window, Environment.TickCount64 - 1000);
            Check(!(bool)method.Invoke(window, new object[] { path, true })!,
                $"An isolated {extension} selection starts without a parser-repeat delay.");
            Check((bool)method.Invoke(window, new object[] { path, true })!,
                $"A rapid repeated {extension} request still coalesces before starting another parser.");
        }
        last.SetValue(window, Environment.TickCount64);
        Check(!(bool)method.Invoke(window, new object[] { Path.Combine(Output, "initial.pdf"), false })!,
            "A first opening never inherits the preceding navigation's repeat delay.");
        Check(last.GetValue(window) is null, "A first opening resets the navigation burst history.");
        last.SetValue(window, Environment.TickCount64);
        window.HidePreview();
        Check(last.GetValue(window) is null, "Hiding ends the adaptive navigation burst session.");
    }

    private static void Reset(App app)
    {
        Write(app, "_selectionReadInFlight", false); Write(app, "_selectionEventPending", false);
        Write(app, "_lastSelectionReadAt", -120L); Write(app, "_lastSelectionEventReadAt", null);
        Write(app, "_lastSelectionChangeAt", 0L); Write(app, "_nextSelectionReadAt", 0L);
    }
    private static void Queue(App app, long now) => Invoke(app, "QueueSelectionEvent", now);
    private static void Begin(App app, long now) => Invoke(app, "BeginSelectionRead", now);
    private static void Finish(App app, long now)
    { Invoke(app, "SetNextSelectionPoll", now); Write(app, "_selectionReadInFlight", false); }
    private static void Invoke(App app, string method, long now) => typeof(App).GetMethod(method, Methods)!.Invoke(app, new object[] { now });
    private static T Read<T>(App app, string name) => (T)typeof(App).GetField(name, Methods)!.GetValue(app)!;
    private static void Write(App app, string name, object? value) => typeof(App).GetField(name, Methods)!.SetValue(app, value);
    private static void Check(bool success, string message)
    { if (!success) throw new InvalidOperationException("FAIL: " + message); Checks.Add(message); Console.WriteLine("PASS: " + message); }
    private static void WriteResult(bool passed, string? error) => File.WriteAllText(Path.Combine(Output, "result.json"),
        JsonSerializer.Serialize(new { Passed = passed, Checks, Error = error }, new JsonSerializerOptions { WriteIndented = true }));
}
