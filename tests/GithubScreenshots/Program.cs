using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using WebView2 = Microsoft.Web.WebView2.Wpf.WebView2CompositionControl;
using QuickPreview;

internal static class Program
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly string ProjectRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(45);
    private static MainWindow preview = null!;
    private sealed record Scenario(string Name, string Fixture, string Theme, string View, string? Browser = null);
    private static readonly Scenario[] Gallery =
    {
        new("3d-model", "model", "light", "ModelView", "ModelWebView"),
        new("spreadsheet", "spreadsheet", "light", "SpreadsheetView", "SpreadsheetWebView"),
        new("pdf", "pdf", "light", "PdfView", "PdfWebView"),
        new("archive", "archive", "dark", "ArchiveView"),
        new("source-code", "json", "dark", "TextView"),
        new("image", "image", "dark", "ImageView"),
        new("word", "word", "light", "TextView"),
        new("step-model", "step", "light", "ModelView", "ModelWebView"),
        new("step-source", "step", "dark", "SourceView"),
        new("folder", "folder", "light", "FolderView"),
        new("comparison", "image", "dark", "ImageView"),
        new("search", "archive", "light", "ArchiveView")
    };

    [STAThread]
    private static int Main()
    {
        var app = new App();
        app.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", Private)!;
        app.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), app, startup);
        var exit = 1;
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await RunAsync(app); exit = 0; }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally
            {
                if (preview is not null)
                {
                    preview.HidePreview();
                    Invoke("StopOriginLifetimeMonitoring");
                    foreach (var name in new[] { "ModelWebView", "PdfWebView", "SpreadsheetWebView" })
                        Element<WebView2>(name).Dispose();
                }
                app.Shutdown();
                Dispatcher.ExitAllFrames();
            }
        }));
        Dispatcher.Run();
        return exit;
    }

    private static async Task RunAsync(App app)
    {
        if (!File.Exists(Path.Combine(ProjectRoot, "QuickPreview.csproj")))
            throw new InvalidOperationException("Unexpected screenshot project location.");
        var directory = Path.Combine(AppContext.BaseDirectory, "generated-demo-files", Guid.NewGuid().ToString("N"));
        var fixtures = DemoFixtures.Create(directory);
        foreach (var path in fixtures.Values)
            if (!Path.GetFullPath(path).StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Only generated demo inputs can be opened.");
        var hashes = fixtures.ToDictionary(pair => pair.Key, pair => Hash(pair.Value));
        var pending = Path.Combine(directory, "captures");
        Directory.CreateDirectory(pending);
        var manifest = new List<object>();

        var themeType = typeof(App).Assembly.GetType("QuickPreview.ThemeService", true)!;
        using var theme = (IDisposable)Activator.CreateInstance(themeType, nonPublic: true)!;
        void ApplyTheme(string name)
        {
            Environment.SetEnvironmentVariable("QUICKPREVIEW_TEST_THEME", name);
            themeType.GetMethod("ApplyTheme", Private)!.Invoke(theme, null);
        }

        preview = new MainWindow { ShowInTaskbar = false, ShowActivated = false };
        app.MainWindow = preview;
        preview.IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) throw new InvalidOperationException("The capture host must stay hidden.");
        };
        CoreWebView2Environment.SetLoaderDllFolderPath(AppContext.BaseDirectory);
        Field("_webEnvironmentTask").SetValue(preview, CoreWebView2Environment.CreateAsync(
            userDataFolder: Path.Combine(AppContext.BaseDirectory, "BrowserProfile")));

        foreach (var scenario in Gallery)
        {
            Console.WriteLine("Rendering " + scenario.Name);
            ApplyTheme(scenario.Theme);
            var path = fixtures[scenario.Fixture];
            var second = scenario.Name == "comparison" ? fixtures["sunset"] : null;
            // Use the startup path that holds presentation until Explorer confirms the selection.
            await ((Task)Invoke("LoadRequestAsync", path, true, false, false, scenario.View == "SourceView", second, true)!).WaitAsync(Budget);
            if (Field("_sourceProbeTask").GetValue(preview) is Task probe) await probe.WaitAsync(Budget);
            if (Field("_sourceLoadTask").GetValue(preview) is Task source) await source.WaitAsync(Budget);
            if (Element<Grid>(scenario.View).Visibility != Visibility.Visible ||
                Element<Grid>("LoadingView").Visibility == Visibility.Visible ||
                Element<Border>("RepresentationBar").Visibility != Visibility.Visible ||
                !Element<Button>("OpenFileButton").IsEnabled)
                throw new InvalidOperationException(scenario.Name + " is not ready. " + Element<TextBlock>("ErrorText").Text);
            if (scenario.View == "SourceView" && Element<TextBox>("SourcePreviewText").Text.Length == 0)
                throw new InvalidOperationException("Missing STEP source.");
            if (scenario.View == "FolderView")
            {
                var files = Element<ListView>("FolderEntriesList");
                if (files.Items.Count != 12) throw new InvalidOperationException("Demo folder listing is incomplete.");
                files.SelectedItem = files.Items.Cast<object>().Single(item =>
                    (string?)item.GetType().GetProperty("Name")?.GetValue(item) == "Bracket.step");
            }
            if (scenario.Name == "search")
            {
                Invoke("OpenPreviewSearch");
                Element<TextBox>("SearchBox").Text = "docs/";
                Invoke("RefreshPreviewSearch");
                if (Element<ListView>("ArchiveEntriesList").Items.Count != 12)
                    throw new InvalidOperationException("Missing archive search results.");
            }
            if (second is not null && Element<Image>("SecondPicture").Source is null)
                throw new InvalidOperationException("Missing second image.");
            Field("_preparedBounds").SetValue(preview, null);
            if (scenario.View == "ImageView" && second is null) Invoke("FitImageToViewport");
            var browser = scenario.Browser is null ? null : Element<WebView2>(scenario.Browser);
            var destination = Path.Combine(pending, scenario.Name + ".png");
            var size = await CaptureAsync(preview, destination, browser);
            if (Hash(path) != hashes[scenario.Fixture]) throw new InvalidOperationException("Modified demo input.");
            manifest.Add(new { Screenshot = Path.GetFileName(destination), DemoFile = Path.GetFileName(path),
                scenario.Theme, size.Width, size.Height, FixtureSha256 = hashes[scenario.Fixture],
                SecondFile = Path.GetFileName(second), SecondSha256 = second is null ? null : hashes["sunset"],
                ScreenshotSha256 = Hash(destination) });
        }

        preview.HidePreview();
        ApplyTheme("dark");
        var settings = new SettingsWindow { ShowInTaskbar = false, ShowActivated = false };
        typeof(SettingsWindow).GetMethod("Window_Loaded", Private)!.Invoke(settings, new object[] { settings, new RoutedEventArgs() });
        if (((TextBlock)settings.FindName("StatusText")).Text.Length != 0)
            throw new InvalidOperationException("Settings failed to initialize.");
        var settingsPath = Path.Combine(pending, "settings.png");
        var settingsSize = await CaptureAsync(settings, settingsPath, null);
        manifest.Add(new { Screenshot = "settings.png", DemoFile = (string?)null, Theme = "dark", settingsSize.Width,
            settingsSize.Height, FixtureSha256 = (string?)null, ScreenshotSha256 = Hash(settingsPath) });
        foreach (var fixture in fixtures)
            if (Hash(fixture.Value) != hashes[fixture.Key]) throw new InvalidOperationException("Modified demo input " + fixture.Key);

        File.WriteAllText(Path.Combine(pending, "manifest.json"), JsonSerializer.Serialize(new
        {
            GeneratedDemoInputsOnly = true, SourceInputsUnchanged = true,
            CaptureMethod = "Hidden WPF visual tree with WebView2 pixels at the original control bounds",
            Screenshots = manifest
        }, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        }) + "\n");
        var output = Path.Combine(ProjectRoot, "assets", "screenshots");
        Directory.CreateDirectory(output);
        foreach (var file in Directory.EnumerateFiles(pending))
        {
            var target = Path.Combine(output, Path.GetFileName(file));
            if (!File.Exists(target) || Hash(target) != Hash(file)) File.Copy(file, target, overwrite: true);
        }
        Console.WriteLine($"PASS {manifest.Count} offscreen captures. All demo inputs unchanged.");
    }

    private static async Task<(int Width, int Height)> CaptureAsync(Window host, string path, WebView2? browser)
    {
        var surface = (FrameworkElement)host.Content;
        var size = new Size(host.Width, host.Height);
        void Layout()
        {
            surface.Measure(size);
            surface.Arrange(new Rect(size));
            surface.UpdateLayout();
        }
        Layout();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Layout();
        if (host.IsVisible) throw new InvalidOperationException("Unexpected visible host.");
        if (host == preview && Element<Image>("SecondPicture").Source is not null)
        {
            Invoke("FitComparison");
            Layout();
        }
        var bitmap = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(surface);
        if (browser is not null)
        {
            // Hidden WPF composition controls do not paint WebView2's external surface.
            var bounds = browser.TransformToAncestor(surface).TransformBounds(new Rect(browser.RenderSize));
            var pixels = await CaptureBrowserAsync(browser, bounds).WaitAsync(Budget);
            var visual = new DrawingVisual();
            using (var draw = visual.RenderOpen()) draw.DrawImage(pixels, bounds);
            bitmap.Render(visual);
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        encoder.Save(output);
        return (bitmap.PixelWidth, bitmap.PixelHeight);
    }

    private static async Task<BitmapSource> CaptureBrowserAsync(WebView2 control, Rect bounds)
    {
        var core = control.CoreWebView2;
        if (core is null || core.IsSuspended || bounds.Width < 1 || bounds.Height < 1)
            throw new InvalidOperationException("WebView2 has no active surface.");
        // The WPF wrapper hides its controller when the top-level HWND is hidden.
        // Enable only the child compositor for the duration of this capture. The
        // wrapper has no public controller accessor in the pinned WebView2 SDK.
        var web = typeof(WebView2).GetField("m_webview2Base", Private)?.GetValue(control);
        if (web?.GetType().GetProperty("CoreWebView2Controller", Private | BindingFlags.Public)
            ?.GetValue(web) is not CoreWebView2Controller controller)
            throw new InvalidOperationException("Check the WebView2 SDK controller accessor.");
        var wasVisible = controller.IsVisible;
        try
        {
            controller.IsVisible = true;
            await core.ExecuteScriptAsync(@"window.galleryReady = false;
                document.fonts.ready.then(() => requestAnimationFrame(() =>
                    requestAnimationFrame(() => window.galleryReady = true)));");
            for (int attempt = 0; attempt < 50; attempt++)
            {
                await Task.Delay(100);
                if (await core.ExecuteScriptAsync("window.galleryReady") != "true") continue;
                using var stream = new MemoryStream();
                await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
                stream.Position = 0;
                var frame = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (Math.Abs(frame.PixelWidth * bounds.Height / frame.PixelHeight - bounds.Width) > 2) continue;
                // The PDF toolbar can arrive after the document has already painted.
                if (HasContrast(frame, 0.25, 0.75) &&
                    (control.Name != "PdfWebView" || HasContrast(frame, 0, 0.065))) return frame;
            }
            throw new InvalidOperationException(control.Name + " has no complete frame.");
        }
        finally { controller.IsVisible = wasVisible; }
    }

    private static bool HasContrast(BitmapSource image, double start, double end)
    {
        var rgb = new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0);
        var row = new byte[image.PixelWidth * 4];
        int low = 255, high = 0;
        for (int y = (int)(image.PixelHeight * start); y < image.PixelHeight * end; y += 3)
        {
            rgb.CopyPixels(new Int32Rect(0, y, image.PixelWidth, 1), row, row.Length, 0);
            for (int x = image.PixelWidth / 4; x < image.PixelWidth * 3 / 4; x += 4)
            {
                int i = x * 4;
                int value = (row[i] + row[i + 1] + row[i + 2]) / 3;
                low = Math.Min(low, value);
                high = Math.Max(high, value);
            }
            if (high - low > 35) return true;
        }
        return false;
    }

    private static T Element<T>(string name) where T : FrameworkElement => (T)preview.FindName(name);
    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, Private)!;
    private static object? Invoke(string method, params object?[] values) =>
        typeof(MainWindow).GetMethod(method, Private)!.Invoke(preview, values);

    private static string Hash(string path)
    {
        if (File.Exists(path)) return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        var entries = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).OrderBy(value => value, StringComparer.Ordinal)
            .Select(value => Path.GetRelativePath(path, value) + "|" + Hash(value));
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", entries))));
    }
}
