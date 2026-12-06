using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Wpf;
using WebView2 = Microsoft.Web.WebView2.Wpf.WebView2CompositionControl;
using QuickPreview;

internal static class Program
{
    private static readonly Type Service = typeof(App).Assembly.GetType("QuickPreview.ExplorerSelectionService", true)!;
    private static readonly Type Hook = typeof(App).Assembly.GetType("QuickPreview.GlobalKeyboardHook", true)!;
    private static int _exit, _checks;

    [STAThread]
    private static int Main()
    {
        var app = new App();
        app.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        app.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), app, startup);
        app.DispatcherUnhandledException += (_, args) =>
        {
            Console.Error.WriteLine(args.Exception);
            _exit = 1;
            args.Handled = true;
        };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await RunAsync(app); }
            catch (Exception error) { Console.Error.WriteLine(error); _exit = 1; }
            finally { app.Shutdown(); Dispatcher.ExitAllFrames(); }
        }));
        Dispatcher.Run();
        return _exit;
    }

    private static async Task RunAsync(App app)
    {
        // The real desktop is necessary here: ShellWindows enumeration does not
        // contain it, and its HWND is not an Explorer CabinetWClass window.
        using var desktop = new DesktopFixture();
        MainWindow? preview = null;
        Window? unrelated = null;
        try
        {
            preview = new MainWindow();
            app.MainWindow = preview;
            typeof(App).GetField("_previewWindow", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(app, preview);

            await desktop.ForegroundAsync();
            await desktop.SelectAsync(desktop.FirstPath);
            Check((bool)Invoke("IsDesktopWindow", desktop.Handle)!, "Native desktop host is recognized");
            var tab = (IntPtr)Invoke("GetActiveExplorerTab", desktop.Handle)!;
            Check(tab == desktop.ViewHandle, "Desktop origin uses the live SHELLDLL_DefView identity");
            Check(CanHandleSpace(), "Space is accepted with a selected desktop file");
            var actual = (string?)Invoke("TryGetSelectedPath");
            Check(string.Equals(actual, desktop.FirstPath, StringComparison.OrdinalIgnoreCase), "Real desktop selection resolves the exact filesystem path");
            var identity = Property("OriginIdentity")!;
            Check(Invoke("CheckOriginLifetime", identity)!.ToString() == "Alive", "Desktop origin passes native lifetime checks");
            Check((bool)Property("HasOriginWindow")! && (bool)Property("IsOriginTabActive")!, "Desktop origin remains attached and active");
            Invoke("ForgetOriginWindow");

            // Exercise the production asynchronous Space opening path, including
            // foreground/tab/generation checks on the actual Shell desktop.
            Toggle(app);
            await WaitAsync(() => preview.IsVisible && Text(preview) == DesktopFixture.FirstText, "Space opens selected desktop text");
            Check(Native.GetForegroundWindow() == desktop.Handle, "Opening preview preserves desktop keyboard focus");
            Check((string?)Invoke("TryGetSelectedPathInOriginWindow") == desktop.FirstPath, "Bound desktop can be polled while preview is visible");
            Toggle(app);
            await WaitAsync(() => !preview.IsVisible, "Second Space hides preview");
            Check(Property("OriginIdentity") is null, "Closing preview forgets desktop identity");

            await desktop.ForegroundAsync();
            await desktop.SelectAsync(desktop.SecondPath);
            Toggle(app);
            await WaitAsync(() => preview.IsVisible && Text(preview) == DesktopFixture.SecondText, "Space can reopen the next desktop selection");

            await desktop.SelectAsync(desktop.FirstPath);
            Check((string?)Invoke("TryGetSelectedPathInOriginWindow") == desktop.FirstPath, "Polling follows a changed desktop selection");
            typeof(MainWindow).GetMethod("UpdatePreviewFromExplorer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(preview, new object[] { desktop.FirstPath });
            await WaitAsync(() => Text(preview) == DesktopFixture.FirstText, "Preview updates to another selected desktop file");
            Check(Native.GetForegroundWindow() == desktop.Handle, "Selection update does not steal desktop focus");

            // A navigation result may be a neighboring user icon. Only inspect
            // the returned path and restore the fixture selection immediately.
            // Do not open, rename, delete, or change any neighboring item.
            var direction = Enum.Parse(typeof(App).Assembly.GetType("QuickPreview.NavigationDirection", true)!, "Down");
            var navigated = (string?)Invoke("TryNavigateInOriginWindow", direction);
            Check(!string.IsNullOrWhiteSpace(navigated), "Directional navigation reads the live desktop Shell view");
            Check(Native.GetForegroundWindow() == desktop.Handle, "Desktop navigation retains foreground");
            await desktop.SelectAsync(desktop.FirstPath);

            unrelated = new Window
            {
                Title = "QuickPreview owned ordinary-input fixture", Width = 260, Height = 110,
                Content = new TextBox { Text = "Ordinary application input", Margin = new Thickness(12) }
            };
            unrelated.Show();
            await Native.ForegroundAsync(new WindowInteropHelper(unrelated).Handle);
            Check(!CanHandleSpace(), "Space remains available to unrelated application text input");
            Check((string?)Invoke("TryGetSelectedPathInTab", desktop.Handle, desktop.ViewHandle) is null,
                "Queued desktop read is rejected after foreground changes");

            preview.HidePreview();
            await desktop.ForegroundAsync();
            await desktop.BeginRenameAsync(desktop.FirstPath);
            if (desktop.RenameEditHandle != IntPtr.Zero)
            {
                Check(!CanHandleSpace(), "Desktop filename editing retains normal Space input");
                desktop.CancelRename();
            }
            else throw new InvalidOperationException("Could not establish native desktop rename edit fixture.");

            Console.WriteLine($"PASS Desktop preview: {_checks} native Shell, Space, lifetime, selection, navigation and input-guard checks.");
        }
        finally
        {
            desktop.CancelRename();
            preview?.HidePreview();
            if (preview is not null)
            {
                typeof(MainWindow).GetMethod("StopOriginLifetimeMonitoring", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(preview, null);
                foreach (var name in new[] { "ModelWebView", "PdfWebView", "SpreadsheetWebView" })
                    (preview.FindName(name) as WebView2)?.Dispose();
            }
            unrelated?.Close();
            Invoke("ForgetOriginWindow");
        }
    }

    private static string Text(MainWindow window) => ((TextBox)window.FindName("PreviewText")).Text;
    private static object? Invoke(string method, params object[] args) => Service.GetMethod(method,
        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.Invoke(null, args);
    private static object? Property(string name) => Service.GetProperty(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null);
    private static bool CanHandleSpace() => (bool)Hook.GetMethod("CanHandleSpace", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null)!;
    private static void Toggle(App app) => typeof(App).GetMethod("TogglePreview", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(app, null);
    private static async Task WaitAsync(Func<bool> ready, string label)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(label);
            await Task.Delay(25);
        }
        Check(true, label);
    }
    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException("FAIL: " + message);
        _checks++;
        Console.WriteLine("PASS: " + message);
    }
}

internal sealed class DesktopFixture : IDisposable
{
    internal const string FirstText = "QuickPreview desktop fixture A: exact selected desktop file.";
    internal const string SecondText = "QuickPreview desktop fixture B: independent selected desktop file.";
    private readonly object _shell, _windows, _desktop, _browser, _view, _document, _folder;
    private readonly List<object> _originalSelection = new();
    private readonly object? _originalFocus;
    private readonly IntPtr _originalForeground = Native.GetForegroundWindow();
    internal IntPtr Handle { get; }
    internal IntPtr ViewHandle { get; }
    internal IntPtr RenameEditHandle { get; private set; }
    internal string FirstPath { get; }
    internal string SecondPath { get; }

    internal DesktopFixture()
    {
        var prefix = "QuickPreview-DesktopSmoke-" + Guid.NewGuid().ToString("N");
        var directory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        FirstPath = Path.Combine(directory, prefix + "-A.txt");
        SecondPath = Path.Combine(directory, prefix + "-B.txt");
        _shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
        _windows = ((dynamic)_shell).Windows();
        object location = 0, root = 0;
        int handle;
        _desktop = ((dynamic)_windows).FindWindowSW(ref location, ref root, 8, out handle, 1);
        var sid = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");
        var iid = typeof(IShellBrowser).GUID;
        Marshal.ThrowExceptionForHR(((IServiceProvider)_desktop).QueryService(ref sid, ref iid, out _browser));
        Marshal.ThrowExceptionForHR(((IShellBrowser)_browser).QueryActiveShellView(out _view));
        Marshal.ThrowExceptionForHR(((IShellView)_view).GetWindow(out var viewHandle));
        ViewHandle = viewHandle;
        Handle = Native.GetAncestor(viewHandle, 2);
        var dispatch = new Guid("00020400-0000-0000-C000-000000000046");
        Marshal.ThrowExceptionForHR(((IShellView)_view).GetItemObject(0, ref dispatch, out _document));
        _folder = ((dynamic)_document).Folder;
        object? selected = null;
        try
        {
            selected = ((dynamic)_document).SelectedItems();
            for (var index = 0; index < (int)((dynamic)selected).Count; index++)
                _originalSelection.Add(((dynamic)selected).Item(index));
            _originalFocus = ((dynamic)_document).FocusedItem;
        }
        finally { Release(selected); }
        File.WriteAllText(FirstPath, FirstText);
        File.WriteAllText(SecondPath, SecondText);
        Native.SHChangeNotify(0x2, 0x1005, FirstPath, IntPtr.Zero);
        Native.SHChangeNotify(0x2, 0x1005, SecondPath, IntPtr.Zero);
    }

    internal async Task SelectAsync(string path)
    {
        var timer = Stopwatch.StartNew();
        object? item = null;
        try
        {
            while (item is null)
            {
                item = ((dynamic)_folder).ParseName(Path.GetFileName(path));
                if (item is not null) break;
                if (timer.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("Desktop did not discover fixture file");
                await Task.Delay(40);
            }
            var actualPath = (string)((dynamic)item).Path;
            if (!string.Equals(actualPath, path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Desktop ParseName did not return the fixture path");
            while (true)
            {
                ((dynamic)_document).SelectItem(item, 0x1 | 0x4 | 0x8 | 0x10);
                await Task.Delay(80);
                object? selected = null, first = null;
                try
                {
                    selected = ((dynamic)_document).SelectedItems();
                    if ((int)((dynamic)selected).Count == 1)
                    {
                        first = ((dynamic)selected).Item(0);
                        if (string.Equals((string)((dynamic)first).Path, path, StringComparison.OrdinalIgnoreCase)) break;
                    }
                }
                finally { Release(first); Release(selected); }
                if (timer.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("Desktop view did not select the fixture file");
            }
        }
        finally { Release(item); }
    }

    internal Task ForegroundAsync() => Native.ForegroundAsync(Handle);

    internal async Task BeginRenameAsync(string path)
    {
        object? item = null;
        try
        {
            item = ((dynamic)_folder).ParseName(Path.GetFileName(path));
            ((dynamic)_document).SelectItem(item, 0x3 | 0x4 | 0x8 | 0x10);
            await Task.Delay(250);
            var info = new Native.GuiThreadInfo { Size = Marshal.SizeOf<Native.GuiThreadInfo>() };
            if (Native.GetGUIThreadInfo(Native.GetWindowThreadProcessId(Handle, IntPtr.Zero), ref info) &&
                Native.Class(info.Focus).Contains("Edit", StringComparison.OrdinalIgnoreCase))
                RenameEditHandle = info.Focus;
        }
        finally { Release(item); }
    }

    internal void CancelRename()
    {
        if (RenameEditHandle == IntPtr.Zero) return;
        _ = Native.SendMessageTimeout(RenameEditHandle, 0x0100, new IntPtr(0x1B), IntPtr.Zero, 2, 1000, out _);
        _ = Native.SendMessageTimeout(RenameEditHandle, 0x0101, new IntPtr(0x1B), IntPtr.Zero, 2, 1000, out _);
        RenameEditHandle = IntPtr.Zero;
    }

    public void Dispose()
    {
        CancelRename();
        try
        {
            // Clear only the test's selection state, then restore the exact COM
            // items that were selected before the fixture touched the desktop.
            object? selected = null;
            var current = new List<object>();
            try
            {
                selected = ((dynamic)_document).SelectedItems();
                for (var index = 0; index < (int)((dynamic)selected).Count; index++) current.Add(((dynamic)selected).Item(index));
                foreach (var item in current) ((dynamic)_document).SelectItem(item, 0);
            }
            finally { foreach (var item in current) Release(item); Release(selected); }
            foreach (var item in _originalSelection) ((dynamic)_document).SelectItem(item, 0x1);
            if (_originalFocus is not null) ((dynamic)_document).SelectItem(_originalFocus, 0x10);
        }
        catch (COMException error) { Console.Error.WriteLine("Desktop selection restore: " + error.Message); }
        finally
        {
            foreach (var item in _originalSelection) Release(item);
            Release(_originalFocus);
            Release(_folder); Release(_document); Release(_view); Release(_browser); Release(_desktop); Release(_windows); Release(_shell);
            foreach (var path in new[] { FirstPath, SecondPath })
                if (File.Exists(path)) File.Delete(path);
            if (_originalForeground != IntPtr.Zero && Native.IsWindow(_originalForeground))
                _ = Native.SetForegroundWindow(_originalForeground);
        }
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig] int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object value);
    }
    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out IntPtr window);
        void ContextSensitiveHelp(); void InsertMenusSB(); void SetMenuSB(); void RemoveMenusSB();
        void SetStatusTextSB(); void EnableModelessSB(); void TranslateAcceleratorSB(); void BrowseObject();
        void GetViewStateStream(); void GetControlWindow(); void SendControlMsg();
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.Interface)] out object view);
    }
    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellView
    {
        [PreserveSig] int GetWindow(out IntPtr window);
        void ContextSensitiveHelp(); void TranslateAccelerator(); void EnableModeless(); void UIActivate();
        void Refresh(); void CreateViewWindow(); void DestroyViewWindow(); void GetCurrentInfo();
        void AddPropertySheetPages(); void SaveViewState();
        [PreserveSig] int SelectItem(IntPtr pidl, int flags);
        [PreserveSig] int GetItemObject(uint flags, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object view);
    }
}

internal static class Native
{
    internal static async Task ForegroundAsync(IntPtr window)
    {
        for (var attempt = 0; attempt < 5 && GetForegroundWindow() != window; attempt++)
        {
            _ = SetForegroundWindow(window);
            var source = GetCurrentThreadId();
            var target = GetWindowThreadProcessId(window, IntPtr.Zero);
            var previous = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
            var attachPrevious = previous != 0 && previous != source && AttachThreadInput(source, previous, true);
            var attachTarget = target != 0 && target != source && target != previous && AttachThreadInput(source, target, true);
            try { _ = SetActiveWindow(window); _ = SetForegroundWindow(window); }
            finally
            {
                if (attachTarget) _ = AttachThreadInput(source, target, false);
                if (attachPrevious) _ = AttachThreadInput(source, previous, false);
            }
            if (GetForegroundWindow() != window) SwitchToThisWindow(window, true);
            await Task.Delay(100);
        }
        await Task.Delay(70);
        if (GetForegroundWindow() != window) throw new InvalidOperationException("Could not establish fixture foreground.");
    }

    internal static string Class(IntPtr window)
    {
        var text = new StringBuilder(256);
        _ = GetClassName(window, text, text.Capacity);
        return text.ToString();
    }
    [StructLayout(LayoutKind.Sequential)] internal struct GuiThreadInfo
    {
        public int Size;
        public uint Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public int Left, Top, Right, Bottom;
    }
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] internal static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr process);
    [DllImport("kernel32.dll")] internal static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] internal static extern bool AttachThreadInput(uint first, uint second, bool attach);
    [DllImport("user32.dll")] internal static extern IntPtr SetActiveWindow(IntPtr window);
    [DllImport("user32.dll")] internal static extern void SwitchToThisWindow(IntPtr window, bool altTab);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetClassName(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll")] internal static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] internal static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] internal static extern void SHChangeNotify(uint type, uint flags, string item, IntPtr second);
}
