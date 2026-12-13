using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using QuickPreview;

/// <summary>Owns only a newly observed Explorer HWND. Never closes/reconfigures an existing window.</summary>
internal sealed class PhotoExplorerSession : IDisposable
{
    private const BindingFlags Methods = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly App _app;
    private readonly MainWindow _preview;
    private readonly DispatcherTimer _selectionTimer, _wakeTimer;
    private readonly DependencyPropertyChangedEventHandler _visibilityChanged;
    private readonly Action _originClosed;
    private readonly WinEventProc _callback;
    private readonly List<long> _events = new();
    private object? _shell, _windows, _explorer, _document, _folder;
    private IntPtr _hook;
    private bool _disposed;
    internal IntPtr Handle { get; private set; }
    internal bool OwnsNewWindow { get; private set; }

    private PhotoExplorerSession(App app, MainWindow preview)
    {
        _app = app; _preview = preview;
        Field("_previewWindow").SetValue(app, preview);
        _selectionTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(120) };
        _selectionTimer.Tick += (_, _) => Invoke("SynchronizeExplorerSelection");
        _wakeTimer = new DispatcherTimer(DispatcherPriority.Background);
        _wakeTimer.Tick += (_, _) => { _wakeTimer.Stop(); Invoke("ScheduleSelectionWake"); };
        Field("_selectionTimer").SetValue(app, _selectionTimer);
        Field("_selectionWakeTimer").SetValue(app, _wakeTimer);
        _visibilityChanged = (DependencyPropertyChangedEventHandler)Delegate.CreateDelegate(typeof(DependencyPropertyChangedEventHandler), app,
            typeof(App).GetMethod("PreviewVisibilityChanged", Methods)!);
        preview.IsVisibleChanged += _visibilityChanged;
        _originClosed = (Action)Delegate.CreateDelegate(typeof(Action), app, typeof(App).GetMethod("PreviewOriginClosed", Methods)!);
        typeof(MainWindow).GetEvent("OriginClosed", Methods)!.GetAddMethod(true)!.Invoke(preview, new object[] { _originClosed });
        _callback = SelectionEvent;
    }

    internal static async Task<PhotoExplorerSession> OpenAsync(App app, MainWindow preview, string directory)
    {
        var fixture = new PhotoExplorerSession(app, preview);
        try
        {
            fixture._shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!);
            fixture._windows = ((dynamic)fixture._shell!).Windows();
            var previous = new HashSet<IntPtr>();
            for (var index = 0; index < (int)((dynamic)fixture._windows!).Count; index++)
            {
                object? candidate = null;
                try { candidate = ((dynamic)fixture._windows).Item(index); previous.Add(new IntPtr(Convert.ToInt64(((dynamic)candidate!).HWND))); }
                catch (COMException) { }
                finally { Release(candidate); }
            }
            // Same mechanism as RapidSelectionSmoke. A pre-existing HWND is skipped
            // before reading its folder, including an already-open identical folder.
            using var launcher = Process.Start(new ProcessStartInfo("explorer.exe", $"/n,\"{directory}\"") { UseShellExecute = true });
            var clock = Stopwatch.StartNew();
            while (fixture._explorer is null && clock.Elapsed < TimeSpan.FromSeconds(15))
            {
                for (var index = 0; index < (int)((dynamic)fixture._windows).Count; index++)
                {
                    object? candidate = null, document = null, folder = null, self = null;
                    try
                    {
                        candidate = ((dynamic)fixture._windows).Item(index);
                        var handle = new IntPtr(Convert.ToInt64(((dynamic)candidate!).HWND));
                        if (handle == IntPtr.Zero || previous.Contains(handle)) continue;
                        document = ((dynamic)candidate).Document; folder = ((dynamic)document).Folder; self = ((dynamic)folder).Self;
                        if (!string.Equals(Path.GetFullPath((string)((dynamic)self).Path).TrimEnd('\\', '/'), directory.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) continue;
                        fixture.Handle = handle; fixture.OwnsNewWindow = true; fixture._explorer = candidate; candidate = null; break;
                    }
                    catch (Exception error) when (error is COMException or ArgumentException or IOException) { }
                    finally { Release(self); Release(folder); Release(document); Release(candidate); }
                }
                if (fixture._explorer is null) await Task.Delay(80);
            }
            if (fixture._explorer is null)
                throw new InvalidOperationException("Windows did not provide a new Explorer HWND for the folder; pre-existing windows were ignored and are not owned by this test.");
            fixture._document = ((dynamic)fixture._explorer).Document; fixture._folder = ((dynamic)fixture._document).Folder;
            // No sort, view, column or folder settings are changed.
            await fixture.ForegroundAsync();
            var thread = Native.GetWindowThreadProcessId(fixture.Handle, out var process);
            fixture._hook = Native.SetWinEventHook(0x8006, 0x8009, IntPtr.Zero, fixture._callback, process, thread, 0x0002);
            if (fixture._hook == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Could not attach the window-thread selection event hook.");
            return fixture;
        }
        catch { fixture.Dispose(); throw; }
    }

    internal void Select(string path, bool notify = true)
    {
        EnsureForeground(); object? item = null;
        try
        {
            item = ((dynamic)_folder!).ParseName(Path.GetFileName(path));
            if (item is null) throw new InvalidOperationException("Selected file was not found in the owned Explorer folder.");
            ((dynamic)_document!).SelectItem(item, 0x1 | 0x4 | 0x8 | 0x10);
            // Model the production passive-arrow notification after a real
            // owned Explorer selection. Older baselines have no such callback.
            // This excludes low-level hook/physical key latency explicitly.
            var wake = typeof(App).GetMethod("WakeAfterExplorerNavigation", Methods);
            if (notify && wake is not null)
            {
                var service = typeof(App).Assembly.GetType("QuickPreview.ExplorerSelectionService", true)!;
                var generation = (int)service.GetProperty("OriginGeneration", Methods)!.GetValue(null)!;
                wake.Invoke(_app, new object[] { Handle, generation, Stopwatch.GetTimestamp() });
            }
        }
        finally { Release(item); }
    }
    internal void TogglePreview() => Invoke("TogglePreview");
    internal (int Count, double? FirstMs) EventsAfter(long started)
    {
        var timestamps = _events.Where(value => value >= started).ToArray();
        return (timestamps.Length, timestamps.Length == 0 ? null : (timestamps[0] - started) * 1000d / Stopwatch.Frequency);
    }
    internal void AssertPreviewState()
    {
        EnsureForeground();
        var preview = new WindowInteropHelper(_preview).Handle;
        if (!_preview.IsVisible || !Native.IsWindowVisible(preview) || !Native.IsAbove(preview, Handle) || (Native.GetWindowLong(preview, -20) & 0x8) != 0)
            throw new InvalidOperationException("Preview visibility/stacking/topmost state changed while Explorer retained focus.");
        var service = typeof(App).Assembly.GetType("QuickPreview.ExplorerSelectionService", true)!;
        if (!(bool)service.GetMethod("IsOriginWindow", Methods)!.Invoke(null, new object[] { Handle })!)
            throw new InvalidOperationException("Production origin is not the exclusively owned Explorer HWND.");
    }
    private void SelectionEvent(IntPtr hook, uint type, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        try
        {
            if (_disposed || Native.GetAncestor(window, 2) != Handle) return;
            _events.Add(Stopwatch.GetTimestamp());
            Invoke("ExplorerSelectionChanged", hook, type, window, objectId, childId, thread, time);
        }
        catch (Exception error) { Console.Error.WriteLine("Owned Explorer event callback: " + error.GetType().Name); }
    }
    private async Task ForegroundAsync()
    {
        if (Native.GetForegroundWindow() == Handle) return;
        _ = Native.SetForegroundWindow(Handle);
        if (Native.GetForegroundWindow() != Handle)
        {
            var foregroundThread = Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out _);
            var targetThread = Native.GetWindowThreadProcessId(Handle, out _); var currentThread = Native.GetCurrentThreadId();
            var attached = foregroundThread != 0 && foregroundThread != currentThread && Native.AttachThreadInput(currentThread, foregroundThread, true);
            var attachedTarget = targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread && Native.AttachThreadInput(currentThread, targetThread, true);
            try { Native.ShowWindow(Handle, 9); Native.BringWindowToTop(Handle); Native.SetActiveWindow(Handle); Native.SetForegroundWindow(Handle); }
            finally
            {
                if (attachedTarget) Native.AttachThreadInput(currentThread, targetThread, false);
                if (attached) Native.AttachThreadInput(currentThread, foregroundThread, false);
            }
            if (Native.GetForegroundWindow() != Handle) Native.SwitchToThisWindow(Handle, true);
        }
        await Task.Delay(50); EnsureForeground();
    }
    private void EnsureForeground()
    {
        if (Native.GetForegroundWindow() != Handle) throw new InvalidOperationException("Could not retain foreground on the test's own Explorer window. No pre-existing Explorer was selected or closed.");
    }
    private void Invoke(string method, params object[] arguments) => typeof(App).GetMethod(method, Methods)!.Invoke(_app, arguments);
    private static FieldInfo Field(string name) => typeof(App).GetField(name, Methods)!;
    private static void Release(object? value) { if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        if (_hook != IntPtr.Zero) { Native.UnhookWinEvent(_hook); _hook = IntPtr.Zero; }
        _selectionTimer.Stop(); _wakeTimer.Stop();
        _preview.IsVisibleChanged -= _visibilityChanged;
        typeof(MainWindow).GetEvent("OriginClosed", Methods)!.GetRemoveMethod(true)!.Invoke(_preview, new object[] { _originClosed });
        Field("_selectionTimer").SetValue(_app, null); Field("_selectionWakeTimer").SetValue(_app, null);
        if (OwnsNewWindow && _explorer is not null && Handle != IntPtr.Zero)
        {
            try { ((dynamic)_explorer).Quit(); } catch (COMException) { }
        }
        Release(_folder); Release(_document); Release(_explorer); Release(_windows); Release(_shell);
        _folder = _document = _explorer = _windows = _shell = null;
        GC.KeepAlive(_callback);
    }
    private delegate void WinEventProc(IntPtr hook, uint type, IntPtr window, int objectId, int childId, uint thread, uint time);
    private static class Native
    {
        internal static bool IsAbove(IntPtr above, IntPtr below)
        {
            var visited = new HashSet<IntPtr>();
            for (var handle = GetWindow(below, 3); handle != IntPtr.Zero && visited.Add(handle); handle = GetWindow(handle, 3)) if (handle == above) return true;
            return false;
        }
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] internal static extern IntPtr GetWindow(IntPtr window, uint command);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] internal static extern int GetWindowLong(IntPtr window, int index);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] internal static extern bool AttachThreadInput(uint from, uint to, bool attach);
        [DllImport("user32.dll")] internal static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")] internal static extern bool BringWindowToTop(IntPtr window);
        [DllImport("user32.dll")] internal static extern IntPtr SetActiveWindow(IntPtr window);
        [DllImport("user32.dll")] internal static extern void SwitchToThisWindow(IntPtr window, bool altTab);
        [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc callback, uint process, uint thread, uint flags);
        [DllImport("user32.dll")] internal static extern bool UnhookWinEvent(IntPtr hook);
    }
}
