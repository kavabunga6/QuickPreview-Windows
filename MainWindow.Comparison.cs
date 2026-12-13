using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Point = System.Windows.Point;
using Image = System.Windows.Controls.Image;

namespace QuickPreview;

public partial class MainWindow
{
    internal bool IsComparingImages => _secondPath is not null;
    private string? _secondPath;
    private int _comparisonMode;
    private Vector _comparisonOffset;
    private Point _comparisonDrag;

    private static async Task<BitmapSource> ReadComparisonImageAsync(string path, CancellationToken token)
    {
        var extended = ExtendedImagePreviewService.Supports(path);
        var preview = await RustPreviewBackend.TryImageAsync(extended ? "image" : "native-image", path, token)
            ?? (extended ? await ExtendedImagePreviewService.LoadAsync(path, token)
                         : await NativeImagePreviewService.LoadAsync(path, token));
        token.ThrowIfCancellationRequested();
        return preview.Image;
    }

    private async Task<bool> TryCompareImagesAsync(string path, string other, CancellationToken token)
    {
        if (!IsOrdinaryRasterPreview(path) || !IsOrdinaryRasterPreview(other) ||
            string.Equals(path, other, StringComparison.OrdinalIgnoreCase)) return false;
        var first = await ReadComparisonImageAsync(path, token);
        BitmapSource second;
        try { second = await ReadComparisonImageAsync(other, token); }
        catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested();
            ShowBitmap(first, "Не удалось показать второе изображение");
            return true;
        }
        token.ThrowIfCancellationRequested();
        _secondPath = other;
        FirstPicture.Source = first;
        SecondPicture.Source = second;
        FirstCaption.Text = "A   " + Path.GetFileName(path);
        SecondCaption.Text = "B   " + Path.GetFileName(other);
        ImageScrollViewer.Visibility = Visibility.Collapsed;
        CompareModeButton.Visibility = ComparisonPanel.Visibility = Visibility.Visible;
        _imageFitMode = true;
        SetComparisonMode(0);
        ShowOnly(ImageView);
        return true;
    }

    private void ResetComparison()
    {
        if (!IsComparingImages) return;
        _secondPath = null;
        _comparisonMode = 0;
        ComparisonPanel.ReleaseMouseCapture();
        FirstPicture.Source = SecondPicture.Source = null;
        FirstCaption.Text = SecondCaption.Text = string.Empty;
        CompareModeButton.Visibility = ComparisonPanel.Visibility = Visibility.Collapsed;
        ImageScrollViewer.Visibility = Visibility.Visible;
    }

    private void SetComparisonMode(int mode)
    {
        _comparisonMode = mode;
        FirstImageColumn.Width = mode == 2 ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        SecondImageColumn.Width = mode == 1 ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        CompareModeButton.Content = mode switch { 0 => "A/B", 1 => "B", _ => "Рядом" };
        if (Preview.RequestedPath is { } primary && _secondPath is { } secondary)
        {
            var target = mode == 2 ? secondary : primary;
            FileNameText.Text = mode == 0 ? $"{Path.GetFileName(primary)}   /   {Path.GetFileName(secondary)}" : Path.GetFileName(target);
            FileMetaText.Text = mode == 0 ? "Команды для A" : mode == 1 ? "Сравнение   ·   A" : "Сравнение   ·   B";
            SetDisplayed(new(target, false));
        }
        if (_imageFitMode) FitComparison();
        else LayoutComparison();
    }

    private void FitComparison()
    {
        if (!IsComparingImages || ComparisonPanel.ActualWidth <= 0 ||
            FirstPicture.Source is not BitmapSource a || SecondPicture.Source is not BitmapSource b) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var width = ComparisonPanel.ActualWidth / (_comparisonMode == 0 ? 2 : 1) - 4;
        var height = ComparisonPanel.ActualHeight - 26;
        _imageZoom = Math.Max(0.001, Math.Min(1, Math.Min(width * dpi.DpiScaleX / Math.Max(a.PixelWidth, b.PixelWidth),
            height * dpi.DpiScaleY / Math.Max(a.PixelHeight, b.PixelHeight))));
        _imageFitMode = true;
        _comparisonOffset = default;
        LayoutComparison();
    }

    private void LayoutComparison()
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        var width = ComparisonPanel.ActualWidth / (_comparisonMode == 0 ? 2 : 1) - 4;
        var height = ComparisonPanel.ActualHeight - 26;
        void Position(Image picture)
        {
            if (picture.Source is not BitmapSource source) return;
            picture.Width = source.PixelWidth * _imageZoom / dpi.DpiScaleX;
            picture.Height = source.PixelHeight * _imageZoom / dpi.DpiScaleY;
            Canvas.SetLeft(picture, (width - picture.Width) / 2 + _comparisonOffset.X);
            Canvas.SetTop(picture, (height - picture.Height) / 2 + _comparisonOffset.Y);
        }
        Position(FirstPicture);
        Position(SecondPicture);
        ImageZoomText.Text = $"{_imageZoom:P0}";
    }

    private void SetComparisonZoom(double value)
    {
        var zoom = Math.Clamp(value, 0.001, ImageZoomSteps[^1]);
        _comparisonOffset *= zoom / _imageZoom;
        _imageZoom = zoom;
        _imageFitMode = false;
        LayoutComparison();
    }

    private void Compare_Wheel(object sender, MouseWheelEventArgs e)
    {
        SetComparisonZoom(_imageZoom * Math.Pow(1.15, e.Delta / 120.0));
        e.Handled = true;
    }

    private void Compare_Down(object sender, MouseButtonEventArgs e)
    {
        _comparisonDrag = e.GetPosition(ComparisonPanel);
        ComparisonPanel.CaptureMouse();
    }

    private void Compare_Move(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!ComparisonPanel.IsMouseCaptured) return;
        var current = e.GetPosition(ComparisonPanel);
        _comparisonOffset += current - _comparisonDrag;
        _comparisonDrag = current;
        _imageFitMode = false;
        LayoutComparison();
    }

    private void Compare_Up(object sender, MouseButtonEventArgs e) => ComparisonPanel.ReleaseMouseCapture();

    private void Compare_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!IsComparingImages) return;
        if (_imageFitMode) FitComparison();
        else LayoutComparison();
    }

    private void CompareMode_Click(object sender, RoutedEventArgs e) => SetComparisonMode((_comparisonMode + 1) % 3);
}
