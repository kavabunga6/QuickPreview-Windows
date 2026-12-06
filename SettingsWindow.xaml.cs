using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace QuickPreview;

public partial class SettingsWindow : Window
{
    private const double PreferredHeight = 520;
    private const double PreferredMinHeight = 420;
    private const double WorkingAreaMargin = 32;
    private const string DeveloperGithubUrl = "https://github.com/kavabunga6";
    private const string DeveloperSupportUrl = "https://boosty.to/kavabunga6";
    private const string DeveloperEmailUrl = "mailto:devkondrashin@gmail.com";

    private bool _clampingToWorkArea;

    public SettingsWindow() => InitializeComponent();

    private void Window_SourceInitialized(object? sender, EventArgs e) => ClampToWorkingArea(clampPosition: false);

    private void Window_LocationChanged(object? sender, EventArgs e)
    {
        if (IsLoaded)
            // Update the monitor's size limit without fighting a titlebar drag
            // across monitor boundaries. Placement is constrained when opened.
            ClampToWorkingArea(clampPosition: false);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        ClampToWorkingArea(clampPosition: true);
        try
        {
            StartupToggle.IsChecked = StartupService.IsEnabled();
            var version = Assembly.GetExecutingAssembly().GetName().Version;
            VersionText.Text = $"QuickPreview {version?.Major}.{version?.Minor}.{version?.Build}";
        }
        catch (Exception exception)
        {
            StatusText.Text = exception.Message;
        }
    }

    private void ClampToWorkingArea(bool clampPosition)
    {
        if (_clampingToWorkArea)
            return;

        var handle = new WindowInteropHelper(this).Handle;
        var source = handle == IntPtr.Zero ? null : HwndSource.FromHwnd(handle);
        if (source?.CompositionTarget is null)
            return;

        var workAreaPixels = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        var fromDevice = source.CompositionTarget.TransformFromDevice;
        var topLeft = fromDevice.Transform(new System.Windows.Point(workAreaPixels.Left, workAreaPixels.Top));
        var bottomRight = fromDevice.Transform(new System.Windows.Point(workAreaPixels.Right, workAreaPixels.Bottom));
        var constraints = CalculateHeightConstraints(bottomRight.Y - topLeft.Y);

        _clampingToWorkArea = true;
        try
        {
            // Lower MinHeight first so a compact high-DPI work area can constrain
            // the window. The center ScrollViewer absorbs the remaining reduction.
            MinHeight = constraints.MinHeight;
            MaxHeight = constraints.MaxHeight;
            Height = constraints.Height;

            if (!clampPosition)
                return;

            var margin = WorkingAreaMargin / 2;
            Top = CalculateClampedCoordinate(Top, topLeft.Y, bottomRight.Y, Height, margin);
            var windowWidth = ActualWidth > 0 ? ActualWidth : Width;
            Left = CalculateClampedCoordinate(Left, topLeft.X, bottomRight.X, windowWidth, margin);
        }
        finally
        {
            _clampingToWorkArea = false;
        }
    }

    private static (double MinHeight, double MaxHeight, double Height) CalculateHeightConstraints(double workingAreaHeight)
    {
        var availableHeight = Math.Max(1, Math.Floor(workingAreaHeight - WorkingAreaMargin));
        return (Math.Min(PreferredMinHeight, availableHeight),
            availableHeight,
            Math.Min(PreferredHeight, availableHeight));
    }

    private static double CalculateClampedCoordinate(double current, double workStart, double workEnd,
        double windowSize, double margin)
    {
        var minimum = workStart + margin;
        var maximum = Math.Max(minimum, workEnd - windowSize - margin);
        return Math.Clamp(double.IsNaN(current) ? minimum : current, minimum, maximum);
    }

    private void StartupToggle_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StartupService.SetEnabled(StartupToggle.IsChecked == true);
            StatusText.Text = StartupToggle.IsChecked == true
                ? "Автозапуск включён."
                : "Автозапуск выключен.";
        }
        catch (Exception exception)
        {
            StartupToggle.IsChecked = !StartupToggle.IsChecked;
            StatusText.Text = $"Не удалось изменить автозапуск: {exception.Message}";
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        Close();
        e.Handled = true;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void OpenGithubButton_Click(object sender, RoutedEventArgs e) => OpenExternal(DeveloperGithubUrl);

    private void EmailButton_Click(object sender, RoutedEventArgs e) => OpenExternal(DeveloperEmailUrl);

    private void SupportButton_Click(object sender, RoutedEventArgs e) => OpenExternal(DeveloperSupportUrl);

    private void OpenExternal(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Не удалось открыть ссылку: {exception.Message}";
        }
    }
}
