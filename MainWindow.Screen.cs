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
}
