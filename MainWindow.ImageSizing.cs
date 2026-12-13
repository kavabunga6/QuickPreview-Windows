using System.Windows;
using System.Windows.Controls;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace QuickPreview;

public partial class MainWindow
{
    private Size? _largeImageWindowSize;
    private Size? _lastAutomaticImageSize;
    private bool _compactImageWindow;
    private bool _imageWindowManuallySized;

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

    private void ResetImageSizingSession()
    {
        _largeImageWindowSize = _lastAutomaticImageSize = null;
        _compactImageWindow = _imageWindowManuallySized = false;
    }

    private void SizeImageWindow(Size preferred, Rect area, double maximumContentWidth, double maximumContentHeight)
    {
        if (_resetPreparedWindowSize) ResetImageSizingSession();
        // A maximized viewer fits its content without modifying RestoreBounds.
        if (WindowState == WindowState.Maximized) return;

        var center = _resetPreparedWindowSize
            ? new Point(area.Left + area.Width / 2, area.Top + area.Height / 2)
            : new Point(Left + Width / 2, Top + Height / 2);
        if (!_resetPreparedWindowSize && _lastAutomaticImageSize is { } last &&
            (Math.Abs(Width - last.Width) > 1 || Math.Abs(Height - last.Height) > 1))
        {
            _largeImageWindowSize = new Size(Width, Height);
            _imageWindowManuallySized = true;
        }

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
        if (!compact)
        {
            if (_largeImageWindowSize is { } large)
                desired = _imageWindowManuallySized ? large :
                    new Size(Math.Max(large.Width, preferred.Width), Math.Max(large.Height, preferred.Height));
            _largeImageWindowSize = desired;
        }
        _compactImageWindow = compact;
        desired = new Size(Math.Max(MinWidth, Math.Min(area.Width * 0.94, desired.Width)),
            Math.Max(MinHeight, Math.Min(area.Height * 0.94, desired.Height)));
        if (!compact) _largeImageWindowSize = desired;

        var left = Math.Clamp(center.X - desired.Width / 2, area.Left, Math.Max(area.Left, area.Right - desired.Width));
        var top = Math.Clamp(center.Y - desired.Height / 2, area.Top, Math.Max(area.Top, area.Bottom - desired.Height));
        ApplyPreviewBounds(new Rect(new Point(left, top), desired));
        _lastAutomaticImageSize = desired;
    }
}
