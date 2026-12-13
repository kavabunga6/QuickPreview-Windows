using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuickPreview;

internal static class Program
{
    private static int _exit, _checks;
    private static readonly List<object> Measurements = new();
    private static readonly List<string> Failures = new();

    [STAThread]
    private static int Main()
    {
        var app = new App(); app.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        app.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), app, startup);
        app.DispatcherUnhandledException += (_, e) => { Failures.Add(e.Exception.ToString()); e.Handled = true; _exit = 1; };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await RunAsync(app); }
            catch (Exception error) { Console.Error.WriteLine(error); _exit = 1; }
            finally { Environment.SetEnvironmentVariable("QUICKPREVIEW_TEST_THEME", null); app.Shutdown(); Dispatcher.ExitAllFrames(); }
        }));
        Dispatcher.Run(); return _exit;
    }

    private static async Task RunAsync(App app)
    {
        var output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../screenshots"));
        var fixtures = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../artifacts/fixtures"));
        Directory.CreateDirectory(output); Directory.CreateDirectory(fixtures);
        var files = new[]
        {
            (Name: "shot.png", Label: "short"),
            (Name: "ice_screenshot_20260823-233859.png", Label: "ordinary"),
            (Name: "Очень длинное оригинальное имя изображения со всеми деталями и пояснениями которое должно корректно сокращаться в узком окне предпросмотра.png", Label: "long")
        };
        foreach (var file in files) WritePng(Path.Combine(fixtures, file.Name));

        var window = new MainWindow(); app.MainWindow = window;
        var themeType = typeof(App).Assembly.GetType("QuickPreview.ThemeService", true)!;
        using var theme = (IDisposable)Activator.CreateInstance(themeType, nonPublic: true)!;
        themeType.GetMethod("RegisterWindow")!.Invoke(theme, new object[] { window });
        try
        {
            foreach (var themeName in new[] { "light", "dark" })
            {
                Environment.SetEnvironmentVariable("QUICKPREVIEW_TEST_THEME", themeName);
                themeType.GetMethod("ApplyTheme", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(theme, null);
                foreach (var file in files)
                {
                    var path = Path.Combine(fixtures, file.Name);
                    await ((Task)typeof(MainWindow).GetMethod("ShowPreviewAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(window, new object[] { path, true, false, false, false })!).WaitAsync(TimeSpan.FromSeconds(15));
                    Check(window.IsVisible && Control<FrameworkElement>(window, "ImageView").IsVisible,
                        themeName + ": " + file.Label + " PNG loads through the real preview pipeline");
                    foreach (var width in new[] { 520d, 700d, 1040d })
                    foreach (var scale in new[] { 1d, 1.25d })
                    {
                        window.Width = width; window.Height = 500;
                        await FinishLayoutAsync(window);
                        using (ScaleText(window, scale))
                        {
                            await FinishLayoutAsync(window);
                            var scenario = $"{file.Label}-{themeName}-{width:0}-{scale * 100:0}";
                            Measure(window, scenario, file.Label);
                            Capture(window, Path.Combine(output, scenario));
                        }
                    }
                    window.HidePreview();
                }
            }
        }
        finally
        {
            window.HidePreview();
            typeof(MainWindow).GetMethod("StopOriginLifetimeMonitoring", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
        }
        File.WriteAllText(Path.Combine(output, "measurements.json"), JsonSerializer.Serialize(new { Checks = _checks, Cases = Measurements, Failures }, new JsonSerializerOptions { WriteIndented = true }));
        foreach (var failure in Failures) Console.Error.WriteLine(failure);
        if (Failures.Count > 0) throw new InvalidOperationException($"Header layout has {Failures.Count} defects");
        Console.WriteLine($"PASS header layout: {_checks} assertions across {Measurements.Count} cases; full-window and header captures: {output}");
    }

    private static void Measure(MainWindow window, string scenario, string label)
    {
        var titleControl = Control<StackPanel>(window, "HeaderTitle");
        var title = Bounds(titleControl, window);
        var panel = Bounds((FrameworkElement)titleControl.Parent, window);
        var actions = Bounds(Control<StackPanel>(window, "HeaderActions"), window);
        var fileNameControl = Control<TextBlock>(window, "FileNameText");
        var metadataControl = Control<TextBlock>(window, "FileMetaText");
        var filename = Bounds(fileNameControl, window);
        var metadata = Bounds(metadataControl, window);
        var bar = Bounds(Control<Border>(window, "RepresentationBar"), window);
        var close = Bounds(Control<Button>(window, "ClosePreviewButton"), window);
        var representation = Control<Border>(window, "RepresentationBar");
        var first = Bounds(Control<TabItem>(window, "VisualPreviewTab"), window);
        var second = Bounds(Control<TabItem>(window, "SourcePreviewTab"), window);
        var fullNameWidth = NaturalTextWidth(fileNameControl);
        var fullMetadataWidth = NaturalTextWidth(metadataControl);
        var maximumTitleWidth = Math.Max(0, actions.Left - panel.Left - 12);
        var expectedLeft = Math.Clamp(panel.Left + (panel.Width - title.Width) / 2,
            panel.Left, Math.Max(panel.Left, actions.Left - title.Width - 12));

        Check(title.Left >= panel.Left - 1 && title.Right <= actions.Left - 12 + 1,
            scenario + ": title uses the available header area without action overlap");
        Check(Math.Abs(title.Left - expectedLeft) <= 1.5,
            scenario + ": title prefers window center and clamps left only when needed");
        Check(Math.Abs(filename.Left + filename.Width / 2 - title.Left - title.Width / 2) <= 1 &&
              Math.Abs(metadata.Left + metadata.Width / 2 - title.Left - title.Width / 2) <= 1,
            scenario + ": filename and metadata share the title group's center line");
        Check(filename.Bottom <= metadata.Top + 1 && filename.Top >= panel.Top && metadata.Bottom <= panel.Bottom + 1,
            scenario + ": filename and metadata remain separate and fit the titlebar vertically");
        Check(representation.IsVisible && !representation.IsEnabled && !Control<TabControl>(window, "PreviewTabs").IsEnabled,
            scenario + ": PNG keeps its unavailable switcher visible and disabled");
        Check(Math.Abs(close.Top - bar.Top) <= 1 && Math.Abs(close.Bottom - bar.Bottom) <= 1 &&
              Math.Abs(close.Left - bar.Right - 8) <= 1,
            scenario + ": close and representation controls align with the same eight-pixel gap");
        Check(Math.Abs(first.Top - second.Top) <= 1 && Math.Abs(first.Bottom - second.Bottom) <= 1 &&
              first.Width > 0 && Math.Abs(first.Width - second.Width) <= 1,
            scenario + ": representation segments retain aligned equal bounds");
        var next = bar;
        foreach (var (name, gap) in new[] { ("PinFileButton", 8), ("RefreshFileButton", 6), ("SearchFileButton", 6) })
        {
            var action = Control<Button>(window, name);
            var bounds = Bounds(action, window);
            Check(action.IsVisible && Math.Abs(bounds.Width - close.Width) <= 1 &&
                  Math.Abs(bounds.Top - bar.Top) <= 1 && Math.Abs(bounds.Bottom - bar.Bottom) <= 1 &&
                  Math.Abs(next.Left - bounds.Right - gap) <= 1, scenario + ": aligned header action " + name);
            next = bounds;
        }
        Check(Math.Abs(next.Left - actions.Left) <= 1, scenario + ": no empty space before the first action");
        Check(actions.Right <= panel.Right + 1 && Math.Abs(actions.Right - panel.Right) <= 1,
            scenario + ": actions retain the right header inset");

        if (label == "short")
            Check(fullNameWidth <= maximumTitleWidth + 2, scenario + ": the short name fits the narrowest header");
        if (fullNameWidth <= maximumTitleWidth + 2)
            Check(fullNameWidth <= filename.Width + 2, scenario + ": the filename remains complete when it fits");
        if (Math.Max(fullNameWidth, fullMetadataWidth) <= Math.Max(0, 2 * (actions.Left - 12 - (panel.Left + panel.Width / 2))) + 1)
            Check(Math.Abs(title.Left + title.Width / 2 - panel.Left - panel.Width / 2) <= 1.5,
                scenario + ": title remains centered when both full lines fit the center-safe area");
        if (fullNameWidth > maximumTitleWidth + 2)
            Check(fileNameControl.TextTrimming == TextTrimming.CharacterEllipsis && filename.Width <= maximumTitleWidth + 1,
                scenario + ": very long filename retains bounded ellipsis rather than covering actions");

        var handle = new WindowInteropHelper(window).Handle;
        foreach (var name in new[] { "SearchFileButton", "RefreshFileButton", "PinFileButton", "ClosePreviewButton" })
        {
            var control = Control<FrameworkElement>(window, name);
            if (!control.IsVisible || !control.IsEnabled) continue;
            var center = control.PointToScreen(new Point(control.ActualWidth / 2, control.ActualHeight / 2));
            var packed = unchecked((ushort)(int)center.X | ((ushort)(int)center.Y << 16));
            Check(SendMessage(handle, 0x0084, IntPtr.Zero, new IntPtr(packed)).ToInt64() == 1,
                scenario + ": " + name + " remains a native client interaction");
        }
        Measurements.Add(new
        {
            Scenario = scenario, Filename = fileNameControl.Text,
            WindowWidth = window.ActualWidth, FullNameWidth = fullNameWidth, FullMetadataWidth = fullMetadataWidth,
            MaximumTitleWidth = maximumTitleWidth,
            Panel = RectValue(panel), Title = RectValue(title), Actions = RectValue(actions),
            Name = RectValue(filename), Metadata = RectValue(metadata), Switcher = RectValue(bar), Close = RectValue(close)
        });
    }

    private static double NaturalTextWidth(TextBlock text) => new FormattedText(text.Text, CultureInfo.CurrentUICulture,
        text.FlowDirection, new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
        text.FontSize, text.Foreground, null, TextOptions.GetTextFormattingMode(text),
        VisualTreeHelper.GetDpi(text).PixelsPerDip).WidthIncludingTrailingWhitespace;
    private static Rect Bounds(FrameworkElement element, Visual ancestor) => element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));
    private static object RectValue(Rect value) => new { value.X, value.Y, value.Width, value.Height };
    private static T Control<T>(MainWindow window, string name) where T : FrameworkElement => (T)window.FindName(name);
    private static void Check(bool success, string label) { _checks++; if (!success) Failures.Add("FAIL: " + label); }
    private static async Task FinishLayoutAsync(MainWindow window)
    {
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        await Task.Delay(180);
    }
    private static IDisposable ScaleText(MainWindow window, double factor)
    {
        var values = Descendants<FrameworkElement>((DependencyObject)window.Content).Select(element => element switch
        {
            TextBlock text => (Element: (DependencyObject)text, Property: TextBlock.FontSizeProperty, Size: text.FontSize),
            Control control => (Element: (DependencyObject)control, Property: System.Windows.Controls.Control.FontSizeProperty, Size: control.FontSize),
            _ => default
        }).Where(value => value.Element is not null).ToArray();
        foreach (var value in values) value.Element.SetCurrentValue(value.Property, value.Size * factor);
        return new RestoreScope(values.Select(value => new Action(() => value.Element.SetCurrentValue(value.Property, value.Size))).ToArray());
    }
    private sealed class RestoreScope : IDisposable
    {
        private readonly Action[] _restore;
        internal RestoreScope(Action[] restore) => _restore = restore;
        public void Dispose() { foreach (var restore in _restore) restore(); }
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }
    private static void Capture(MainWindow window, string prefix)
    {
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        Save(bitmap, prefix + ".png");
        Save(new CroppedBitmap(bitmap, new Int32Rect(0, 0, bitmap.PixelWidth, Math.Min(bitmap.PixelHeight, 64))), prefix + "-header.png");
    }
    private static void Save(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path); encoder.Save(stream);
    }
    private static void WritePng(string path)
    {
        var bytes = new byte[64 * 64 * 4];
        for (var index = 0; index < bytes.Length; index += 4) { bytes[index] = 192; bytes[index + 1] = 136; bytes[index + 2] = 85; bytes[index + 3] = 255; }
        var bitmap = BitmapSource.Create(64, 64, 96, 96, PixelFormats.Bgra32, null, bytes, 64 * 4);
        Save(bitmap, path);
    }
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
