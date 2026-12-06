using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuickPreview;

internal static class Program
{
    private static int _exit;
    [STAThread]
    private static int Main()
    {
        var app = new App();
        app.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        app.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), app, startup);
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await RunAsync(app); }
            catch (Exception error) { Console.Error.WriteLine(error); _exit = 1; }
            finally { Environment.SetEnvironmentVariable("QUICKPREVIEW_TEST_THEME", null); app.Shutdown(); Dispatcher.ExitAllFrames(); }
        }));
        Dispatcher.Run();
        return _exit;
    }

    private static async Task RunAsync(App app)
    {
        var output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../screenshots"));
        Directory.CreateDirectory(output);
        var themeType = typeof(App).Assembly.GetType("QuickPreview.ThemeService", true)!;
        using var theme = (IDisposable)Activator.CreateInstance(themeType, nonPublic: true)!;
        var checks = 0;
        foreach (var themeName in new[] { "light", "dark" })
        foreach (var scale in new[] { 1d, 1.25d })
        {
            Environment.SetEnvironmentVariable("QUICKPREVIEW_TEST_THEME", themeName);
            themeType.GetMethod("ApplyTheme", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(theme, null);
            var window = new SettingsWindow { Width = 520 };
            themeType.GetMethod("RegisterWindow")!.Invoke(theme, new object[] { window });
            try
            {
                window.Show();
                window.UpdateLayout();
                var fonts = Descendants(window.Content as DependencyObject).Select(item => item switch
                {
                    TextBlock text => (Element: (DependencyObject)text, Property: TextBlock.FontSizeProperty, Size: text.FontSize),
                    Control control => (Element: (DependencyObject)control, Property: Control.FontSizeProperty, Size: control.FontSize),
                    _ => default
                }).Where(item => item.Element is not null).ToArray();
                foreach (var font in fonts) font.Element.SetCurrentValue(font.Property, font.Size * scale);
                await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
                await Task.Delay(180);
                var support = Descendants((DependencyObject)window.Content).OfType<Button>().Single(button =>
                    System.Windows.Automation.AutomationProperties.GetName(button) == "Поддержать разработчика");
                if (!support.IsVisible || support.ActualWidth < 32 || support.ActualHeight < 32)
                    throw new Exception("Support control must remain reachable with a full hit target.");
                var startup = (CheckBox)window.FindName("StartupToggle");
                if (!startup.IsVisible || startup.ActualWidth < 30) throw new Exception("Startup switch is clipped.");
                var content = (FrameworkElement)window.Content;
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth),
                    (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(content);
                var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(output, $"settings-{themeName}-520-{scale * 100:0}.png"));
                encoder.Save(file);
                checks += 2;
            }
            finally { window.Close(); }
        }
        Console.WriteLine($"PASS: {checks} settings control checks and 4 light/dark compact-window captures: {output}");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject? root)
    {
        if (root is null) yield break;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index); yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
