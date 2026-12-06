using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace QuickPreview;

public partial class MainWindow
{
    private static readonly Duration MacChromeEntranceDuration =
        new(TimeSpan.FromMilliseconds(145));

    private bool _macChromeInitialized;

    private void MacChrome_SourceInitialized(object? sender, EventArgs e) => InitializeMacChrome();

    internal void InitializeMacChrome()
    {
        if (_macChromeInitialized)
            return;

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
        // The header and footer are inset by the outer one-DIP border.
        HeaderChrome.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(13, 13, 0, 0);
        BottomToolbar.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(0, 0, 13, 13);
    }

    private void MacChrome_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true)
            AnimatePreviewEntrance();
        else
            ResetMacChromeAnimation();
    }

    internal void AnimatePreviewEntrance()
    {
        if (!IsVisible)
            return;

        if (!SystemParameters.ClientAreaAnimation)
        {
            ResetMacChromeAnimation();
            return;
        }

        // Keep document content stationary while the header and footer appear.
        AnimateChromeElement(HeaderChrome, 0.72, -3);
        AnimateChromeElement(BottomToolbar, 0.72, 3);
    }

    internal void ResetMacChromeAnimation()
    {
        ResetChromeElement(HeaderChrome);
        ResetChromeElement(BottomToolbar);
    }

    private static void AnimateChromeElement(FrameworkElement element, double fromOpacity, double fromOffset)
    {
        var translate = element.RenderTransform as TranslateTransform;
        if (translate is null)
        {
            translate = new TranslateTransform();
            element.RenderTransform = translate;
        }

        element.BeginAnimation(OpacityProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        element.Opacity = 1;
        translate.Y = 0;

        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(fromOpacity, 1, MacChromeEntranceDuration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        }, HandoffBehavior.SnapshotAndReplace);

        if (Math.Abs(fromOffset) > double.Epsilon)
        {
            translate.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(fromOffset, 0, MacChromeEntranceDuration)
                {
                    EasingFunction = easing,
                    FillBehavior = FillBehavior.Stop
                }, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private static void ResetChromeElement(FrameworkElement element)
    {
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = 1;
        if (element.RenderTransform is TranslateTransform translate)
        {
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = 0;
        }
    }
}
