using System.Windows;
using System.Windows.Media;

namespace QuickPreview;

public partial class MainWindow
{
    private bool _macChromeInitialized;

    private void MacChrome_SourceInitialized(object? sender, EventArgs e) => InitializeMacChrome();

    internal void InitializeMacChrome()
    {
        if (_macChromeInitialized) return;
        _macChromeInitialized = true;
        StateChanged += MacChrome_StateChanged;
        UpdateChromeCorners();
        ResetMacChromeAnimation();
    }

    private void MacChrome_StateChanged(object? sender, EventArgs e) => UpdateChromeCorners();

    private void UpdateChromeCorners()
    {
        var maximized = WindowState == WindowState.Maximized;
        WindowSurface.CornerRadius = new CornerRadius(maximized ? 0 : 14);
        HeaderChrome.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(13, 13, 0, 0);
        BottomToolbar.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(0, 0, 13, 13);
    }

    private void MacChrome_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e) => ResetMacChromeAnimation();

    internal void ResetMacChromeAnimation()
    {
        ResetChromeElement(HeaderChrome);
        ResetChromeElement(BottomToolbar);
    }

    private static void ResetChromeElement(FrameworkElement element)
    {
        // Frequent keyboard-driven previews are immediate. Keep no opacity or
        // translation clocks on the chrome, including reopening a cached view.
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = 1;
        if (element.RenderTransform is TranslateTransform translate)
        {
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = 0;
        }
    }
}
