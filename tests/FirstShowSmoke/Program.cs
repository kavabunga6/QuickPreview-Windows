using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using WebView2 = Microsoft.Web.WebView2.Wpf.WebView2CompositionControl;
using QuickPreview;

internal static class Program
{
    private static int _exit, _checks;
    private static readonly List<Exception> DispatcherErrors = new();

    [STAThread]
    private static int Main(string[] args)
    {
        var app = new App();
        app.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        app.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), app, startup);
        app.DispatcherUnhandledException += (_, e) =>
        {
            DispatcherErrors.Add(e.Exception);
            Console.Error.WriteLine(e.Exception);
            _exit = 1;
            e.Handled = true;
        };
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await RunAsync(app, args.Contains("--skip-browser", StringComparer.Ordinal)); }
            catch (Exception error) { Console.Error.WriteLine(error); _exit = 1; }
            finally { app.Shutdown(); Dispatcher.ExitAllFrames(); }
        }));
        Dispatcher.Run();
        return _exit;
    }

    private static async Task RunAsync(App app, bool skipBrowser)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "first-frame-fixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var portrait = Path.Combine(root, "portrait.png");
        var landscape = Path.Combine(root, "landscape.png");
        var text = Path.Combine(root, "ready.txt");
        var replacement = Path.Combine(root, "replacement.txt");
        WritePng(portrait, 1600, 2400);
        WritePng(landscape, 1800, 600);
        File.WriteAllText(text, "First visible frame contains the actual ready text.");
        File.WriteAllText(replacement, "Replacement request wins before the first visible frame.");

        var window = new MainWindow();
        app.MainWindow = window;
        try
        {
            await ReadyFirstFrameAsync(window, portrait, "ImageView", "portrait image");
            await ReadyFirstFrameAsync(window, landscape, "ImageView", "landscape image");
            await ReadyFirstFrameAsync(window, text, "TextView", "local text");
            await CheckLoadingHintAsync(app, window, portrait, text, replacement);

            await BeginShow(window, text).WaitAsync(TimeSpan.FromSeconds(15));
            await WaitAsync(() => window.IsVisible && View(window, "TextView").IsVisible, "corner fixture visible");
            CheckRoundedRegion(window, "Main preview rounded corner clips the native HWND");
            window.Width += 40;
            window.Height += 20;
            await Task.Delay(150);
            CheckRoundedRegion(window, "Resized preview retains native rounded corners");
            window.WindowState = WindowState.Maximized;
            await Task.Delay(150);
            Check(NativeRegionContainsCorner(window), "Maximized preview fills its top-left work-area corner");
            window.WindowState = WindowState.Normal;
            await Task.Delay(150);
            CheckRoundedRegion(window, "Restored preview reapplies native rounded corners");
            window.HidePreview();

            var settings = new SettingsWindow { ShowActivated = false };
            try
            {
                settings.Show();
                await Task.Delay(150);
                CheckRoundedRegion(settings, "Settings window also clips native rounded corners");
            }
            finally { settings.Close(); }

            var pending = BeginShow(window, portrait);
            window.HidePreview();
            using (var closed = new FrameObserver(window))
            {
                await pending.WaitAsync(TimeSpan.FromSeconds(15));
                await Task.Delay(250);
                Check(!window.IsVisible && closed.First is null, "Cancelled hidden preparation never shows late");
            }

            using (var frames = new FrameObserver(window))
            {
                var superseded = BeginShow(window, portrait);
                var current = BeginShow(window, replacement);
                await Task.WhenAll(superseded, current).WaitAsync(TimeSpan.FromSeconds(15));
                await WaitAsync(() => frames.First is not null, "replacement first frame");
                var first = frames.First!;
                Check(first.Name == Path.GetFileName(replacement) && first.Text == File.ReadAllText(replacement),
                    "Superseded preparation cannot publish its content or filename");
            }
            window.HidePreview();

            if (!skipBrowser)
            {
                CoreWebView2Environment.SetLoaderDllFolderPath(AppContext.BaseDirectory);
                RetireWindow(window);
                window = new MainWindow();
                app.MainWindow = window;
                Check(!window.IsVisible && !window.IsLoaded && new WindowInteropHelper(window).Handle == IntPtr.Zero,
                    "Cold PDF case starts without a shown or initialized window");
                Field("_webEnvironmentTask").SetValue(window,
                    CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(root, "WebView2-cold-pdf")));
                var pdf = Path.Combine(AppContext.BaseDirectory, "seed", "preview.pdf");
                var coldPdf = BeginShow(window, pdf);
                await coldPdf.WaitAsync(TimeSpan.FromSeconds(35));
                await WaitAsync(() => window.IsVisible &&
                    (View(window, "PdfView").IsVisible || View(window, "NativePdfView").IsVisible), "PDF visible after hidden preparation", 35000);
                Check(!View(window, "ErrorView").IsVisible, "PDF preparation still reaches a visible working document");
                if (View(window, "PdfView").IsVisible)
                {
                    var browser = (WebView2)window.FindName("PdfWebView");
                    await WaitAsync(() => browser.CoreWebView2 is { IsSuspended: false } && browser.Visibility == Visibility.Visible,
                        "PDF browser resumes while shown", 35000);
                    Check(true, "PDF native browser is visible and running");
                }
                window.HidePreview();

                var model = Path.Combine(root, "tetrahedron.stl");
                File.WriteAllText(model, Tetrahedron);
                RetireWindow(window);
                window = new MainWindow();
                app.MainWindow = window;
                Check(!window.IsVisible && !window.IsLoaded && new WindowInteropHelper(window).Handle == IntPtr.Zero,
                    "Cold STL case starts without a shown or initialized window");
                Field("_webEnvironmentTask").SetValue(window,
                    CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(root, "WebView2-cold-stl")));
                await BeginShow(window, model).WaitAsync(TimeSpan.FromSeconds(35));
                await WaitAsync(() => window.IsVisible && View(window, "ModelView").IsVisible && Field("_modelSession").GetValue(window) is not null,
                    "3D model visible after hidden preparation", 35000);
                var modelBrowser = (WebView2)window.FindName("ModelWebView");
                Check(modelBrowser.CoreWebView2 is { IsSuspended: false } && modelBrowser.Visibility == Visibility.Visible,
                    "3D preparation does not deadlock waiting for an invisible browser");
                window.HidePreview();

                var workbook = Path.Combine(root, "cold-spreadsheet.xlsx");
                WriteWorkbook(workbook);
                RetireWindow(window);
                window = new MainWindow();
                app.MainWindow = window;
                Check(!window.IsVisible && !window.IsLoaded && new WindowInteropHelper(window).Handle == IntPtr.Zero,
                    "Cold spreadsheet case starts without a shown or initialized window");
                Field("_webEnvironmentTask").SetValue(window,
                    CoreWebView2Environment.CreateAsync(userDataFolder: Path.Combine(root, "WebView2-cold-spreadsheet")));
                await BeginShow(window, workbook).WaitAsync(TimeSpan.FromSeconds(35));
                Check(window.IsVisible && View(window, "SpreadsheetView").IsVisible && Field("_spreadsheetSession").GetValue(window) is not null,
                    "Cold spreadsheet preparation reaches a visible loaded session");
                var sheetBrowser = (WebView2)window.FindName("SpreadsheetWebView");
                Check(sheetBrowser.CoreWebView2 is { IsSuspended: false } &&
                    await sheetBrowser.CoreWebView2.ExecuteScriptAsync("document.querySelector('td[data-reference=\"A1\"]')?.textContent.includes('Cold spreadsheet fixture') === true") == "true",
                    "Cold spreadsheet native browser renders the original workbook cell");
                window.HidePreview();
            }
            Check(DispatcherErrors.Count == 0, "No asynchronous dispatcher errors escaped preview preparation");
            Console.WriteLine($"PASS first-show regression: {_checks} first-frame, sizing, cancellation, replacement and browser checks.");
        }
        finally
        {
            RetireWindow(window);
        }
    }

    private static async Task CheckLoadingHintAsync(App app, MainWindow window, string image, string text, string replacement)
    {
        // Hold the real decoder gate to make a slow request deterministic.
        var worker = typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker", true)!;
        var gate = (SemaphoreSlim)worker.GetField("Gate", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var cacheType = typeof(App).Assembly.GetType("QuickPreview.RenderedPreviewCache", true)!;
        var cache = cacheType.GetField("Shared", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        void ClearCache() => cacheType.GetMethod("Clear", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(cache, null);
        await BeginShow(window, text);
        var size = (window.ActualWidth, window.ActualHeight);
        // A cached image correctly bypasses the held decoder gate. These cases
        // specifically exercise a cache miss and delayed loading/cancellation.
        ClearCache();
        await gate.WaitAsync();
        Task? pending = null;
        try
        {
            pending = BeginShow(window, image);
            await Task.Delay(80);
            Check(!HintVisible(window), "A newly changed selection does not flash a loading hint immediately");
            await WaitAsync(() => HintVisible(window), "slow visible loading hint", 3000);
            Check(window.IsVisible && (window.ActualWidth, window.ActualHeight) == size,
                "A slow preview shows its hint inside the existing window without resizing it");
        }
        finally { gate.Release(); if (pending is not null) await pending.WaitAsync(TimeSpan.FromSeconds(15)); }
        Check(View(window, "ImageView").IsVisible && !HintVisible(window), "Ready content replaces the slow-loading hint");

        ClearCache();
        await gate.WaitAsync();
        Task? superseded = null;
        try
        {
            superseded = BeginShow(window, image);
            await BeginShow(window, replacement);
            await Task.Delay(350);
            Check(View(window, "TextView").IsVisible && !HintVisible(window),
                "A fast replacement prevents a superseded request from showing a late hint");
        }
        finally { gate.Release(); if (superseded is not null) await superseded.WaitAsync(TimeSpan.FromSeconds(15)); }

        ClearCache();
        await gate.WaitAsync();
        Task? canceled = null;
        try
        {
            canceled = BeginShow(window, image);
            await WaitAsync(() => HintVisible(window), "hint before close", 3000);
            window.HidePreview();
            await Task.Delay(300);
            Check(!window.IsVisible && !HintVisible(window) && View(window, "LoadingView").Opacity == 0,
                "Closing a slow preview clears its hint and never reopens the window");
        }
        finally { gate.Release(); if (canceled is not null) await canceled.WaitAsync(TimeSpan.FromSeconds(15)); }

        var cold = new MainWindow(); app.MainWindow = cold;
        ClearCache();
        await gate.WaitAsync();
        Task? initial = null;
        try
        {
            using var frames = new FrameObserver(cold);
            initial = BeginShow(cold, image);
            await Task.Delay(350);
            Check(!cold.IsVisible && frames.First is null && View(cold, "LoadingView").Opacity == 0,
                "An initially slow preview remains hidden without a loading window");
        }
        finally
        {
            gate.Release();
            try { if (initial is not null) await initial.WaitAsync(TimeSpan.FromSeconds(15)); }
            finally { RetireWindow(cold); app.MainWindow = window; }
        }
    }

    private static bool HintVisible(MainWindow window) => window.IsVisible &&
        View(window, "LoadingView") is { IsVisible: true, Opacity: > 0.9 };

    private static void RetireWindow(MainWindow window)
    {
        window.HidePreview();
        typeof(MainWindow).GetMethod("StopOriginLifetimeMonitoring", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
        // Hide queues the production browser-suspension policy. Keep controls
        // alive until Application.Shutdown closes all test windows; disposing
        // them before that queued policy runs is not a normal product action.
    }

    private static async Task ReadyFirstFrameAsync(MainWindow window, string path, string contentView, string label)
    {
        using var frames = new FrameObserver(window);
        await BeginShow(window, path).WaitAsync(TimeSpan.FromSeconds(15));
        await WaitAsync(() => frames.First is not null && View(window, contentView).IsVisible, label + " first frame");
        await Task.Delay(250);
        var first = frames.First!;
        Check(first.Name == Path.GetFileName(path) && first.ContentView == contentView,
            label + ": first rendered frame already shows the requested content");
        Check(!first.LoadingVisible && !first.Metadata.Contains("Читаем", StringComparison.Ordinal),
            label + ": first rendered frame has no intermediate loading text");
        Check(Math.Abs(first.Width - window.ActualWidth) <= 1 && Math.Abs(first.Height - window.ActualHeight) <= 1,
            label + ": first rendered window dimensions already equal the final fitted size");
        Check(frames.Sizes.All(size => Math.Abs(size.Width - first.Width) <= 1 && Math.Abs(size.Height - first.Height) <= 1),
            label + ": no visible default-size-to-content-size jump");
        if (contentView == "TextView")
            Check(first.Text == File.ReadAllText(path), label + ": actual text is present in the first frame");
        window.HidePreview();
    }

    private static Task BeginShow(MainWindow window, string path) => (Task)typeof(MainWindow)
        .GetMethod("ShowPreviewAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(window, new object[] { path, true, false, false, false })!;
    private static FrameworkElement View(MainWindow window, string name) => (FrameworkElement)window.FindName(name);
    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static async Task WaitAsync(Func<bool> ready, string label, int milliseconds = 15000)
    {
        var watch = Stopwatch.StartNew();
        while (!ready())
        {
            if (watch.ElapsedMilliseconds > milliseconds) throw new TimeoutException(label);
            await Task.Delay(20);
        }
    }
    private static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException("FAIL: " + label);
        _checks++;
        Console.WriteLine("PASS: " + label);
    }

    private static void CheckRoundedRegion(Window window, string label)
    {
        var region = CreateRectRgn(0, 0, 0, 0);
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            var type = GetWindowRgn(handle, region);
            if (window.AllowsTransparency)
            {
                var surface = window.Content as System.Windows.Controls.Border;
                var alphaDpi = VisualTreeHelper.GetDpi(window);
                Check((GetWindowLongPtr(handle, -20).ToInt64() & 0x00080000L) != 0 && type is 0 or 2 &&
                    surface?.CornerRadius == new CornerRadius(14),
                    label + " uses a layered HWND and a 14-DIP WPF frame without binary rounded-region clipping");
                var alphaRadiusX = (int)Math.Ceiling(14 * alphaDpi.DpiScaleX);
                var alphaRadiusY = (int)Math.Ceiling(14 * alphaDpi.DpiScaleY);
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth * alphaDpi.DpiScaleX),
                    (int)Math.Ceiling(window.ActualHeight * alphaDpi.DpiScaleY), 96 * alphaDpi.DpiScaleX, 96 * alphaDpi.DpiScaleY, PixelFormats.Pbgra32);
                bitmap.Render(surface!);
                var stride = (alphaRadiusX + 1) * 4;
                var corner = new byte[stride * (alphaRadiusY + 1)];
                bitmap.CopyPixels(new Int32Rect(0, 0, alphaRadiusX + 1, alphaRadiusY + 1), corner, stride, 0);
                Check(corner[3] == 0 && corner.Where((_, index) => index % 4 == 3).Any(alpha => alpha is > 0 and < 255),
                    label + " renders a transparent exterior and partially transparent WPF edge pixels");
                return;
            }
            var boxType = GetRgnBox(region, out var box);
            var dpi = VisualTreeHelper.GetDpi(window);
            var radiusX = (int)Math.Ceiling(14 * dpi.DpiScaleX);
            var radiusY = (int)Math.Ceiling(14 * dpi.DpiScaleY);
            Check(type != 0 && boxType != 0 && !PtInRegion(region, box.Left, box.Top) &&
                !PtInRegion(region, box.Left + radiusX / 2, box.Top) && PtInRegion(region, box.Left + radiusX, box.Top) &&
                !PtInRegion(region, box.Left, box.Top + radiusY / 2) && PtInRegion(region, box.Left, box.Top + radiusY),
                label + " with the intended 14-DIP radius, rather than a 14-pixel ellipse diameter");
        }
        finally { if (region != IntPtr.Zero) _ = DeleteObject(region); }
    }

    private static bool NativeRegionContainsCorner(Window window)
    {
        if (window.AllowsTransparency && (window.Content as System.Windows.Controls.Border)?.CornerRadius != new CornerRadius(0))
            return false;
        var region = CreateRectRgn(0, 0, 0, 0);
        try
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (GetWindowRgn(handle, region) == 0) return true;
            // Maximized HWNDs retain an invisible resize border outside the
            // monitor work area. Sample the visible work-area corner, not the
            // off-screen (0,0) corner of that larger native window rectangle.
            var monitor = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetWindowRect(handle, out var bounds) || !GetMonitorInfo(MonitorFromWindow(handle, 2), ref monitor))
                throw new InvalidOperationException("Could not inspect maximized native work-area bounds");
            var x = Math.Max(0, monitor.Work.Left - bounds.Left);
            var y = Math.Max(0, monitor.Work.Top - bounds.Top);
            return PtInRegion(region, x, y);
        }
        finally { if (region != IntPtr.Zero) _ = DeleteObject(region); }
    }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")] private static extern bool PtInRegion(IntPtr region, int x, int y);
    [DllImport("gdi32.dll")] private static extern int GetRgnBox(IntPtr region, out NativeRect bounds);
    [DllImport("user32.dll")] private static extern int GetWindowRgn(IntPtr window, IntPtr region);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor, Work;
        public uint Flags;
    }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    private static void WritePng(string path, int width, int height)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var offset = y * stride + x * 4;
            pixels[offset] = (byte)(100 + x * 100 / width);
            pixels[offset + 1] = (byte)(60 + y * 100 / height);
            pixels[offset + 2] = 45;
            pixels[offset + 3] = 255;
        }
        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void WriteWorkbook(string path)
    {
        var entries = new Dictionary<string, string>
        {
            ["[Content_Types].xml"] = "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/><Override PartName='/xl/worksheets/sheet1.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/></Types>",
            ["_rels/.rels"] = "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='workbook' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='xl/workbook.xml'/></Relationships>",
            ["xl/workbook.xml"] = "<workbook xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><sheets><sheet name='Cold workbook' sheetId='1' r:id='sheet'/></sheets></workbook>",
            ["xl/_rels/workbook.xml.rels"] = "<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='sheet' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet' Target='worksheets/sheet1.xml'/></Relationships>",
            ["xl/worksheets/sheet1.xml"] = "<worksheet xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main'><sheetData><row r='1'><c r='A1' t='inlineStr'><is><t>Cold spreadsheet fixture</t></is></c><c r='B1'><v>42</v></c></row></sheetData></worksheet>"
        };
        using var file = File.Create(path);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create);
        foreach (var (name, value) in entries)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open());
            writer.Write(value);
        }
    }

    private const string Tetrahedron = "solid original\nfacet normal 0 0 -1\nouter loop\nvertex 0 0 0\nvertex 0 1 0\nvertex 1 0 0\nendloop\nendfacet\nfacet normal 0 -1 0\nouter loop\nvertex 0 0 0\nvertex 1 0 0\nvertex 0 0 1\nendloop\nendfacet\nfacet normal -1 0 0\nouter loop\nvertex 0 0 0\nvertex 0 0 1\nvertex 0 1 0\nendloop\nendfacet\nfacet normal 1 1 1\nouter loop\nvertex 1 0 0\nvertex 0 1 0\nvertex 0 0 1\nendloop\nendfacet\nendsolid original";

    private sealed class FrameObserver : IDisposable
    {
        private readonly MainWindow _window;
        internal Snapshot? First { get; private set; }
        internal List<(double Width, double Height)> Sizes { get; } = new();
        internal FrameObserver(MainWindow window)
        {
            _window = window;
            CompositionTarget.Rendering += Render;
        }
        private void Render(object? sender, EventArgs args)
        {
            var handle = new WindowInteropHelper(_window).Handle;
            if (!_window.IsVisible || _window.Opacity <= 0.01 || handle == IntPtr.Zero || !IsWindowVisible(handle)) return;
            var content = new[] { "ImageView", "TextView", "PdfView", "NativePdfView", "ModelView", "ErrorView" }
                .FirstOrDefault(name => View(_window, name).IsVisible) ?? "<none>";
            var loading = View(_window, "LoadingView");
            First ??= new Snapshot(_window.ActualWidth, _window.ActualHeight,
                ((TextBlock)_window.FindName("FileNameText")).Text,
                ((TextBlock)_window.FindName("FileMetaText")).Text, content,
                ((TextBox)_window.FindName("PreviewText")).Text, loading.IsVisible && loading.Opacity > 0.01);
            Sizes.Add((_window.ActualWidth, _window.ActualHeight));
        }
        public void Dispose() => CompositionTarget.Rendering -= Render;
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    }
    private sealed record Snapshot(double Width, double Height, string Name, string Metadata, string ContentView, string Text, bool LoadingVisible);
}
