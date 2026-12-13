using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Screen = System.Windows.Forms.Screen;

namespace QuickPreview;

public partial class MainWindow
{
    private Rect PreviewWorkArea(out DpiScale dpi)
    {
        var handle = new WindowInteropHelper(this).Handle;
        var origin = ExplorerSelectionService.OriginIdentity?.FrameWindow ?? IntPtr.Zero;
        var desktop = ExplorerSelectionService.DesktopSelectionPoint;
        var screen = IsVisible && handle != IntPtr.Zero ? Screen.FromHandle(handle)
            : desktop is { } point ? Screen.FromPoint(point)
            : origin != IntPtr.Zero ? Screen.FromHandle(origin) : Screen.FromHandle(GetForegroundWindow());
        dpi = VisualTreeHelper.GetDpi(this);
        if (!IsVisible)
        {
            var monitor = MonitorFromPoint(new System.Drawing.Point(screen.Bounds.Left, screen.Bounds.Top), 2);
            if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out var x, out var y) == 0 && x > 0 && y > 0)
                dpi = new DpiScale(x / 96d, y / 96d);
        }
        return LogicalArea(screen.WorkingArea, dpi);
    }

    private static Rect LogicalArea(System.Drawing.Rectangle pixels, DpiScale dpi) =>
        new(pixels.X / dpi.DpiScaleX, pixels.Y / dpi.DpiScaleY,
            pixels.Width / dpi.DpiScaleX, pixels.Height / dpi.DpiScaleY);

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(System.Drawing.Point point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);

    private static readonly IntPtr HwndTopmost = new(-1);
    private static readonly IntPtr HwndNotTopmost = new(-2);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoActivate = 0x0010;
    private const int SwRestore = 9;

    private void BringPreviewToFront(bool activateWindow)
    {
        if (!IsVisible)
        {
            if (_preparedBounds is { } bounds)
            {
                _preparedBounds = null;
                ApplyPreviewBounds(bounds);
            }
            ShowActivated = activateWindow;
            Show();
        }

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        if (!activateWindow)
        {
            // HWND_TOP alone can leave a newly shown background-process window
            // behind Explorer. Return to the normal band in the same UI turn.
            _ = SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpShowWindow | SwpNoActivate);
            _ = SetWindowPos(handle, HwndNotTopmost, 0, 0, 0, 0,
                SwpNoMove | SwpNoSize | SwpShowWindow | SwpNoActivate);
            return;
        }

        _ = ShowWindow(handle, SwRestore);

        // A background tray process is not always allowed to activate itself. Moving the
        // preview through the topmost band makes it visible, then immediately returns it
        // to the normal window band so it does not stay above every other application.
        _ = SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpShowWindow);
        _ = SetWindowPos(handle, HwndNotTopmost, 0, 0, 0, 0,
            SwpNoMove | SwpNoSize | SwpShowWindow);
        _ = BringWindowToTop(handle);
        _ = SetForegroundWindow(handle);
        Activate();
        Focus();
    }

    internal bool KeepAboveOriginExplorer()
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
            return false;
        var foreground = GetForegroundWindow();
        if (!ExplorerSelectionService.IsOriginWindow(foreground) || !ExplorerSelectionService.IsOriginTabActive)
            return false;
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return false;

        if (IsWindowAbove(handle, foreground)) return true;
        if (GetForegroundWindow() != foreground) return false;
        _ = SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        if (IsWindowAbove(handle, foreground)) return true;
        if (GetForegroundWindow() != foreground) return false;

        // Background-process foreground policy can ignore HWND_TOP. A transient
        // trip through the topmost band also handles that case without activation.
        _ = SetWindowPos(handle, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        _ = SetWindowPos(handle, HwndNotTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        return IsWindowAbove(handle, foreground);
    }

    private static bool IsWindowAbove(IntPtr window, IntPtr other)
    {
        const uint previousWindow = 3; // GW_HWNDPREV: immediately above this window
        var current = GetWindow(other, previousWindow);
        var visited = new HashSet<IntPtr>();
        for (var count = 0; current != IntPtr.Zero && count < 512 && visited.Add(current); count++)
        {
            if (current == window) return true;
            current = GetWindow(current, previousWindow);
        }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr window,
        IntPtr insertAfter,
        int x,
        int y,
        int width,
        int height,
        uint flags);
}
