using System.Windows;
using System.Windows.Controls;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace QuickPreview;

public partial class MainWindow
{
    private enum PreviewFrame { None, Ordinary, Image, Audio }

    // Survives LoadingView and cancelled requests. A compact photo or the
    // audio player temporarily replaces, but never defines, the reading size.
    private PreviewFrame _frame;
    private Size? _lastFrameSize;
    private Size? _manualWindowSize;
    private Size? _largeImageWindowSize;
    private DpiScale _lastFrameDpi;
    private bool _compactImageWindow;
    private bool _preferSourceWindow;

    private Size ImageFitSpace()
    {
        // A retained image can have an old viewport/scrollbar layout while the
        // next orientation changes the window. Fit against its final client
        // rectangle before any synchronous layout can raise a rendering event.
        var width = WindowState == WindowState.Maximized ? ActualWidth : _preparedBounds?.Width ?? Width;
        var height = WindowState == WindowState.Maximized ? ActualHeight : _preparedBounds?.Height ?? Height;
        var frame = WindowSurface.BorderThickness;
        var border = ImageScrollViewer.BorderThickness;
        var padding = ImageScrollViewer.Padding;
        var margin = ImageScrollViewer.Margin;
        var imagePadding = ImagePanSurface.Padding;
        return new Size(
            Math.Max(1, width - frame.Left - frame.Right - border.Left - border.Right -
                padding.Left - padding.Right - margin.Left - margin.Right - imagePadding.Left - imagePadding.Right),
            Math.Max(1, height - frame.Top - frame.Bottom - ImageChromeHeight(HeaderChrome) - ImageChromeHeight(BottomToolbar) -
                border.Top - border.Bottom - padding.Top - padding.Bottom - margin.Top - margin.Bottom - imagePadding.Top - imagePadding.Bottom));
    }

    private static double ImageChromeHeight(FrameworkElement element)
    {
        if (element.Parent is Grid grid)
        {
            var row = grid.RowDefinitions[Grid.GetRow(element)].Height;
            if (row.IsAbsolute) return row.Value;
        }
        return element.ActualHeight;
    }

    private void FitImageForTargetWindow()
    {
        var available = ImageFitSpace();
        _imageZoom = Math.Min(1, Math.Min(available.Width / _imageNaturalWidth, available.Height / _imageNaturalHeight));
        _imageFitMode = true;
        ApplyImageZoom();
        ImageScrollViewer.ScrollToHorizontalOffset(0);
        ImageScrollViewer.ScrollToVerticalOffset(0);
    }

    private void ResetWindowSizingSession()
    {
        _frame = PreviewFrame.None;
        _largeImageWindowSize = _lastFrameSize = _manualWindowSize = null;
        _compactImageWindow = false;
    }

    private void SizePresentedView(UIElement view)
    {
        if (view == LoadingView || WindowState != WindowState.Normal) return;
        if (_sourceSelected || IsComparingImages) SizeOrdinaryWindow();
        else if (view == AudioView) SetAudioWindowSize();
        else if (view != ImageView) SizeOrdinaryWindow();
    }

    private void SizeOrdinaryWindow()
    {
        if (WindowState != WindowState.Normal || _frame == PreviewFrame.Ordinary) return;
        var area = PreviewWorkArea(out var dpi);
        RememberManualSize(dpi);
        var reading = new Size(Math.Min(1000, area.Width * 0.86), Math.Min(700, area.Height * 0.86));
        ApplyFrame(PreviewFrame.Ordinary, area, dpi, _manualWindowSize ?? reading);
    }

    private void SetAudioWindowSize()
    {
        if (WindowState != WindowState.Normal || _frame == PreviewFrame.Audio) return;
        var area = PreviewWorkArea(out var dpi);
        RememberManualSize(dpi);
        var audio = new Size(Math.Min(960, area.Width * 0.9), Math.Min(540, area.Height * 0.84));
        ApplyFrame(PreviewFrame.Audio, area, dpi, _manualWindowSize ?? audio);
    }

    private void RememberManualSize(DpiScale dpi)
    {
        if (_preparedBounds is not null || _lastFrameSize is not { } last) return;
        // A per-monitor DPI change can preserve either the logical size or
        // the physical rectangle. Neither is a user resize.
        static bool Unchanged(double current, double previous, double from, double to) =>
            Math.Abs(current - previous) <= 1 || Math.Abs(current - previous * from / to) <= 1;
        if (Unchanged(Width, last.Width, _lastFrameDpi.DpiScaleX, dpi.DpiScaleX) &&
            Unchanged(Height, last.Height, _lastFrameDpi.DpiScaleY, dpi.DpiScaleY)) return;
        _manualWindowSize = new Size(Width, Height);
    }

    private static Rect PreviewFrameBounds(Rect area, Point center, Size desired, Size minimum)
    {
        var width = Math.Max(minimum.Width, Math.Min(area.Width, desired.Width));
        var height = Math.Max(minimum.Height, Math.Min(area.Height, desired.Height));
        var left = Math.Clamp(center.X - width / 2, area.Left, Math.Max(area.Left, area.Right - width));
        var top = Math.Clamp(center.Y - height / 2, area.Top, Math.Max(area.Top, area.Bottom - height));
        return new Rect(left, top, width, height);
    }

    private void ApplyFrame(PreviewFrame frame, Rect area, DpiScale dpi, Size desired)
    {
        var center = _frame == PreviewFrame.None || !double.IsFinite(Left) || !double.IsFinite(Top)
            ? new Point(area.Left + area.Width / 2, area.Top + area.Height / 2)
            : new Point(Left + Width / 2, Top + Height / 2);
        var bounds = PreviewFrameBounds(area, center, desired, new Size(MinWidth, MinHeight));
        _frame = frame;
        _lastFrameSize = bounds.Size;
        _lastFrameDpi = dpi;
        if (frame != PreviewFrame.Image) _compactImageWindow = false;
        ApplyPreviewBounds(bounds);
    }

    private void SizeImageWindow(Size preferred, Rect area, DpiScale dpi, double maximumContentWidth, double maximumContentHeight)
    {
        // A maximized viewer fits its content without modifying RestoreBounds.
        if (WindowState != WindowState.Normal) return;
        if (_sourceSelected || (_preferSourceWindow && _sourceProbeTask is { IsCompleted: false }))
        {
            SizeOrdinaryWindow();
            return;
        }
        RememberManualSize(dpi);

        // Small sources remain at native size. Very thin panoramas also need a
        // compact frame, rather than a large canvas mostly filled by margins.
        // Separate enter/leave thresholds prevent size changes near a boundary.
        var smallFraction = _compactImageWindow ? 0.70 : 0.55;
        var aspect = Math.Max(_imageNaturalWidth / _imageNaturalHeight,
            _imageNaturalHeight / _imageNaturalWidth);
        var compact = (_imageNaturalWidth <= maximumContentWidth * smallFraction &&
            _imageNaturalHeight <= maximumContentHeight * smallFraction) ||
            aspect >= (_compactImageWindow ? 3.5 : 4);
        var desired = preferred;
        if (!compact && _largeImageWindowSize is { } large)
            desired = new Size(Math.Max(large.Width, preferred.Width), Math.Max(large.Height, preferred.Height));
        desired = new Size(Math.Min(area.Width * 0.94, desired.Width), Math.Min(area.Height * 0.94, desired.Height));
        if (!compact)
        {
            _largeImageWindowSize = desired;
            desired = _manualWindowSize ?? desired;
        }
        _compactImageWindow = compact;
        ApplyFrame(PreviewFrame.Image, area, dpi, desired);
    }

    private Rect? _preparedBounds;

    private void ApplyPreviewBounds(Rect bounds)
    {
        if (Preview.PresentationPending && !IsVisible)
        {
            _preparedBounds = bounds;
            return;
        }
        if (Math.Abs(Width - bounds.Width) > 0.5) Width = bounds.Width;
        if (Math.Abs(Height - bounds.Height) > 0.5) Height = bounds.Height;
        if (double.IsNaN(Left) || Math.Abs(Left - bounds.Left) > 0.5) Left = bounds.Left;
        if (double.IsNaN(Top) || Math.Abs(Top - bounds.Top) > 0.5) Top = bounds.Top;
    }
}
