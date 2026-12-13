using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace QuickPreview;

public partial class MainWindow
{
    private static readonly double[] ImageZoomSteps =
    {
        0.05, 0.10, 0.125, 0.25, 0.33, 0.50, 0.67, 0.75, 1.0, 1.25, 1.50, 2.0, 3.0, 4.0, 6.0, 8.0
    };

    private double _imageNaturalWidth;
    private double _imageNaturalHeight;
    private double _imageZoom = 1;
    private bool _imageFitMode = true;
    private bool _imagePanning;
    private System.Windows.Point _imagePanStart;
    private double _imagePanHorizontalOffset;
    private double _imagePanVerticalOffset;

    private async Task LoadRenderedImageAsync(string path, bool drawing, CancellationToken token)
    {
        try
        {
            var preview = drawing ? await DrawingPreviewService.LoadAsync(path, token) :
                await ExtendedImagePreviewService.LoadAsync(path, token);
            token.ThrowIfCancellationRequested();
            ShowBitmap(preview.Image, preview.Summary);
        }
        catch (NotSupportedException) when (!drawing && !token.IsCancellationRequested &&
            Path.GetExtension(path).ToLowerInvariant() is ".jxr" or ".hdp" or ".wdp")
        {
            // Optional WIC codecs can support camera/JPEG-XR variants unavailable to
            // the bundled decoder; retain those installed Windows capabilities.
            await LoadNativeImageAsync(path, token);
        }
    }

    private void ShowBitmap(BitmapSource image, string summary)
    {
        EndImagePan();
        ImageScrollViewer.ScrollToHorizontalOffset(0);
        ImageScrollViewer.ScrollToVerticalOffset(0);
        var request = Preview.Token;
        FitWindowToImage(image);
        if (request != Preview.Token || request is { IsCancellationRequested: true }) return;
        // Native window resizing can re-enter WPF rendering. Keep the old
        // bitmap/header paired until the new geometry is ready for its swap.
        PreviewImage.Source = image;
        CommitPendingImageHeader();
        FileMetaText.Text += $"  •  {summary}";
        ShowOnly(ImageView);
        // The new orientation/window can invalidate the old viewport. Fit
        // before the first composition frame, rather than exposing the image
        // at its previous/preferred zoom until a later Loaded callback.
        ImageView.UpdateLayout();
        FitImageToViewport();
        Dispatcher.BeginInvoke(new Action(() => { if (_imageFitMode) FitImageToViewport(); }), DispatcherPriority.Loaded);
    }

    private void FitWindowToImage(BitmapSource bitmap)
    {
        var area = PreviewWorkArea(out var dpi);
        _imageNaturalWidth = bitmap.PixelWidth / Math.Max(dpi.DpiScaleX, 1);
        _imageNaturalHeight = bitmap.PixelHeight / Math.Max(dpi.DpiScaleY, 1);
        var maxContentWidth = area.Width * 0.9;
        var maxContentHeight = Math.Max(180, area.Height * 0.9 - 108);
        _imageZoom = Math.Min(1, Math.Min(maxContentWidth / _imageNaturalWidth, maxContentHeight / _imageNaturalHeight));
        _imageFitMode = true;
        var contentWidth = _imageNaturalWidth * _imageZoom;
        var contentHeight = _imageNaturalHeight * _imageZoom;

        SizeImageWindow(new System.Windows.Size(contentWidth + 36, contentHeight + 108), area, dpi, maxContentWidth, maxContentHeight);
        FitImageForTargetWindow();
    }

    private void FitImageToViewport()
    {
        if (IsComparingImages) { FitComparison(); return; }
        if (_imageNaturalWidth <= 0 || _imageNaturalHeight <= 0 || ImageView.Visibility != Visibility.Visible)
            return;

        FitImageForTargetWindow();
    }

    private void ApplyImageZoom()
    {
        if (_imageNaturalWidth <= 0 || _imageNaturalHeight <= 0)
            return;

        PreviewImage.Width = Math.Max(1, _imageNaturalWidth * _imageZoom);
        PreviewImage.Height = Math.Max(1, _imageNaturalHeight * _imageZoom);
        // Fit mode has no scrollable content. Do not retain the old image's
        // automatic scrollbar measurements across an orientation/zoom change.
        ImageScrollViewer.HorizontalScrollBarVisibility = _imageFitMode ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        ImageScrollViewer.VerticalScrollBarVisibility = _imageFitMode ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        ImageZoomText.Text = $"{Math.Round(_imageZoom * 100):0}%";
        RenderOptions.SetBitmapScalingMode(PreviewImage, BitmapScalingMode.HighQuality);
    }

    private void SetImageZoom(double zoom, System.Windows.Point? viewportAnchor = null)
    {
        if (IsComparingImages) { SetComparisonZoom(zoom); return; }
        if (_imageNaturalWidth <= 0 || _imageNaturalHeight <= 0)
            return;

        var previousZoom = _imageZoom;
        var anchor = viewportAnchor ?? new System.Windows.Point(ImageScrollViewer.ViewportWidth / 2, ImageScrollViewer.ViewportHeight / 2);
        var horizontalOffset = ImageScrollViewer.HorizontalOffset;
        var verticalOffset = ImageScrollViewer.VerticalOffset;

        _imageZoom = Math.Clamp(zoom, ImageZoomSteps[0], ImageZoomSteps[^1]);
        _imageFitMode = false;
        ApplyImageZoom();
        ImageScrollViewer.UpdateLayout();

        var scaleChange = _imageZoom / Math.Max(previousZoom, ImageZoomSteps[0]);
        ImageScrollViewer.ScrollToHorizontalOffset((horizontalOffset + anchor.X) * scaleChange - anchor.X);
        ImageScrollViewer.ScrollToVerticalOffset((verticalOffset + anchor.Y) * scaleChange - anchor.Y);
    }

    private void ImageScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var factor = Math.Pow(1.15, e.Delta / 120.0);
        SetImageZoom(_imageZoom * factor, e.GetPosition(ImageScrollViewer));
        e.Handled = true;
    }

    private void ImagePanSurface_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ImageScrollViewer.ScrollableWidth <= 0 && ImageScrollViewer.ScrollableHeight <= 0)
            return;

        _imagePanning = true;
        _imagePanStart = e.GetPosition(ImageScrollViewer);
        _imagePanHorizontalOffset = ImageScrollViewer.HorizontalOffset;
        _imagePanVerticalOffset = ImageScrollViewer.VerticalOffset;
        ImagePanSurface.Cursor = System.Windows.Input.Cursors.SizeAll;
        ImagePanSurface.CaptureMouse();
        e.Handled = true;
    }

    private void ImagePanSurface_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_imagePanning || e.LeftButton != MouseButtonState.Pressed)
            return;

        var current = e.GetPosition(ImageScrollViewer);
        ImageScrollViewer.ScrollToHorizontalOffset(_imagePanHorizontalOffset - (current.X - _imagePanStart.X));
        ImageScrollViewer.ScrollToVerticalOffset(_imagePanVerticalOffset - (current.Y - _imagePanStart.Y));
        e.Handled = true;
    }

    private void ImagePanSurface_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_imagePanning)
            return;

        EndImagePan();
        e.Handled = true;
    }

    private void ImagePanSurface_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e) => EndImagePan();

    private void EndImagePan()
    {
        _imagePanning = false;
        if (ImagePanSurface.IsMouseCaptured)
            ImagePanSurface.ReleaseMouseCapture();
        ImagePanSurface.Cursor = System.Windows.Input.Cursors.Arrow;
    }

    private void ImageZoomOutButton_Click(object sender, RoutedEventArgs e)
    {
        var next = ImageZoomSteps.LastOrDefault(step => step < _imageZoom - 0.001);
        SetImageZoom(next > 0 ? next : ImageZoomSteps[0]);
    }

    private void ImageZoomInButton_Click(object sender, RoutedEventArgs e)
    {
        var next = ImageZoomSteps.FirstOrDefault(step => step > _imageZoom + 0.001);
        SetImageZoom(next > 0 ? next : ImageZoomSteps[^1]);
    }

    private void ImageActualSizeButton_Click(object sender, RoutedEventArgs e) => SetImageZoom(1);

    private void ImageFitButton_Click(object sender, RoutedEventArgs e) => FitImageToViewport();

    private void ImageView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_imageFitMode)
            Dispatcher.BeginInvoke(new Action(() => { if (_imageFitMode) FitImageToViewport(); }), DispatcherPriority.Loaded);
    }
}
