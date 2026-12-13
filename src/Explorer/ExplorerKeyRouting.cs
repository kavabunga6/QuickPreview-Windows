using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TextBoxBase = System.Windows.Controls.Primitives.TextBoxBase;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;

namespace QuickPreview;

internal static class ExplorerKeyRouting
{
    internal static bool InFileView(IntPtr focus, IntPtr activeTab,
        Func<IntPtr, string> className, Func<IntPtr, IntPtr> parent)
    {
        if (focus == IntPtr.Zero || activeTab == IntPtr.Zero ||
            className(focus) is not ("DirectUIHWND" or "SysListView32" or "SHELLDLL_DefView"))
            return false;
        var inView = false;
        for (var depth = 0; focus != IntPtr.Zero && depth < 16; depth++)
        {
            inView |= className(focus) == "SHELLDLL_DefView";
            if (focus == activeTab) return inView;
            focus = parent(focus);
        }
        return false;
    }

    internal static bool PreviewControlOwnsKey(Key key, DependencyObject? focused)
    {
        var navigation = key is Key.Left or Key.Up or Key.Right or Key.Down;
        var command = key is Key.Enter or Key.Space;
        var zoom = key is Key.Add or Key.Subtract or Key.OemPlus or Key.OemMinus or Key.D0;
        if (!navigation && !command && !zoom) return false;
        for (var current = focused; current is not null;)
        {
            if (current is TextBoxBase or PasswordBox or Microsoft.Web.WebView2.Wpf.WebView2CompositionControl)
                return true;
            if ((navigation || command) && current is Selector or RangeBase or ButtonBase or
                ListBoxItem or TreeViewItem or TabItem or System.Windows.Controls.MenuItem or
                System.Windows.Documents.Hyperlink)
                return true;
            var parent = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current) : null;
            current = parent ?? LogicalTreeHelper.GetParent(current);
        }
        return false;
    }
}
