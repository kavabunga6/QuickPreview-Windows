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
    private const BindingFlags Methods = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly string Output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../artifacts"));
    private static readonly List<string> Checks = new(), Errors = new();
    private static MainWindow? _window;
    private static bool _track;
    private static int _hides, _shows, _visibilityDrops, _exit;

    [STAThread]
    private static int Main()
    {
        Directory.CreateDirectory(Output);
        var application = new App(); application.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", Methods)!;
        application.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), application, startup);
        application.DispatcherUnhandledException += (_, error) => { Errors.Add(error.Exception.ToString()); error.Handled = true; _exit = 1; };
        application.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try { await RunAsync(application); }
            catch (Exception error) { Errors.Add(error.ToString()); Console.Error.WriteLine(error); _exit = 1; }
            finally
            {
                _track = false;
                try
                {
                    _window?.HidePreview();
                    if (_window is not null) typeof(MainWindow).GetMethod("StopOriginLifetimeMonitoring", Methods)!.Invoke(_window, null);
                }
                catch (Exception error) { Errors.Add(error.ToString()); _exit = 1; }
                File.WriteAllText(Path.Combine(Output, "result.json"), JsonSerializer.Serialize(new
                { Passed = _exit == 0 && Errors.Count == 0, Checks, Errors, NativeHides = _hides, NativeShows = _shows, VisibilityDrops = _visibilityDrops },
                    new JsonSerializerOptions { WriteIndented = true }));
                Console.WriteLine($"Image navigation: {Checks.Count} checks; errors={Errors.Count}");
                application.Shutdown(); Dispatcher.ExitAllFrames();
            }
        }));
        Dispatcher.Run(); return _exit;
    }

    private static async Task RunAsync(App app)
    {
        var directory = Path.Combine(Output, "fixtures", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var landscape = Png(directory, "landscape.png", 1600, 900, Color.FromRgb(32, 99, 173));
        var portrait = Png(directory, "portrait.png", 900, 1600, Color.FromRgb(196, 60, 35));
        var wide = Png(directory, "wide.png", 2200, 400, Color.FromRgb(30, 180, 90));
        var tall = Png(directory, "tall.png", 400, 2200, Color.FromRgb(100, 50, 180));
        var tiny = Png(directory, "tiny.png", 64, 48, Color.FromRgb(215, 160, 25));
        _window = new MainWindow(); app.MainWindow = _window;
        _window.IsVisibleChanged += (_, changed) => { if (_track && !(bool)changed.NewValue) _visibilityDrops++; };
        _window.SourceInitialized += (_, _) => HwndSource.FromHwnd(Handle())?.AddHook(
            (IntPtr handle, int message, IntPtr wparam, IntPtr lparam, ref bool handled) =>
            { if (_track && message == 0x0018) { if (wparam == IntPtr.Zero) _hides++; else _shows++; } return IntPtr.Zero; });

        await ShowAsync(portrait);
        Check(_window.Width <= SystemParameters.WorkArea.Width && _window.Height <= SystemParameters.WorkArea.Height,
            "Initial image opening has a bounded natural window size.");
        Check(_window.Width >= _window.MinWidth && _window.Height >= _window.MinHeight,
            "Initial image opening preserves the supported minimum window size.");
        AssertOriginal(portrait);
        await SettleAsync(); AssertFits("Initial image fits its viewport.");
        var firstPortrait = LogicalBounds();
        var handle = Handle(); _track = true;
        Check(Native.IsWindowVisible(handle), "Dedicated test preview has a visible native window.");

        var envelope = await TransitionAsync(landscape, handle);
        Check(envelope.Width >= firstPortrait.Width && envelope.Height >= firstPortrait.Height,
            "The comfortable large-image envelope can grow to accommodate a different orientation.");
        Check(envelope.Width > firstPortrait.Width + 1,
            "A landscape photograph can widen an initial portrait window.");
        foreach (var fixture in new[] { portrait, landscape, portrait })
        {
            var rectangle = await TransitionAsync(fixture, handle);
            Check(SameSize(rectangle, envelope), "Ordinary portrait/landscape photos retain the accumulated comfortable frame.");
        }
        Capture("envelope-portrait.png");

        var compact = await TransitionAsync(tiny, handle);
        Check(compact.Width < envelope.Width - 1 || compact.Height < envelope.Height - 1,
            "A genuinely small image receives a compact window instead of the large photo envelope.");
        AssertNoUpscale(); Capture("tiny-compact.png");
        var restored = await TransitionAsync(landscape, handle);
        Check(SameSize(restored, envelope), "Returning from a tiny image restores the existing large-photo frame.");

        foreach (var fixture in new[] { wide, tall })
        {
            var thin = await TransitionAsync(fixture, handle);
            Check(thin.Width < envelope.Width - 1 || thin.Height < envelope.Height - 1,
                $"Extreme-aspect {fixture.Name} uses a compact frame.");
            AssertNoUpscale();
        }
        Capture("panorama-compact.png");
        restored = await TransitionAsync(portrait, handle);
        Check(SameSize(restored, envelope), "Returning from a panorama restores the accumulated large-photo frame.");

        // Moving the window toward an edge exercises center preservation and
        // clamping without asking the application to make it an exact size.
        _window.Left = SystemParameters.WorkArea.Left + 7;
        _window.Top = SystemParameters.WorkArea.Top + 9;
        await SettleAsync();
        await TransitionAsync(tiny, handle); AssertNoUpscale();
        await TransitionAsync(landscape, handle);

        _window.Width = 760; _window.Height = 560; _window.Left = 101; _window.Top = 81;
        await SettleAsync();
        var manual = LogicalBounds(); var manualNative = Bounds();
        foreach (var fixture in new[] { portrait, landscape, portrait })
        {
            var rectangle = await TransitionAsync(fixture, handle);
            Check(SameSize(rectangle, manual), "Manual resizing is retained across ordinary full-size photographs.");
            Check(Bounds().Equals(manualNative), "Normal-photo navigation preserves the manually chosen native rectangle.");
        }
        Capture("manual-portrait.png");

        Invoke("SetImageZoom", 1d, null!); await SettleAsync();
        var scroll = Control<ScrollViewer>("ImageScrollViewer");
        scroll.ScrollToHorizontalOffset(180); scroll.ScrollToVerticalOffset(220); await SettleAsync();
        Check(!(bool)Field("_imageFitMode")! && scroll.ScrollableHeight > 0,
            "An original-resolution image can still zoom to 100% and scroll.");
        Check(scroll.HorizontalOffset > 0 || scroll.VerticalOffset > 0, "The zoomed image retains real pan offsets before navigation.");
        await TransitionAsync(landscape, handle); await SettleAsync();
        Check((bool)Field("_imageFitMode")!, "A new image returns to fit mode after zooming the previous image.");
        Check(scroll.HorizontalOffset <= 1 && scroll.VerticalOffset <= 1,
            "A new image clears the previous image's pan offsets.");
        Check(SameSize(LogicalBounds(), manual), "Navigation after zoom/pan retains the manual normal-photo frame.");
        AssertFits("The image after zoom/pan fits without changing the normal-photo window.");

        await TransitionAsync(tiny, handle); AssertNoUpscale();
        await TransitionAsync(portrait, handle);
        Check(SameSize(LogicalBounds(), manual), "Compact small-image viewing does not discard the manual normal-photo size.");

        // A held production gate makes all obsolete requests genuinely pending;
        // only the final request may attach a bitmap once the gate is released.
        var cache = typeof(App).Assembly.GetType("QuickPreview.RenderedPreviewCache", true)!;
        cache.GetMethod("Clear", Methods)!.Invoke(cache.GetField("Shared", Methods)!.GetValue(null), null);
        var gate = (SemaphoreSlim)typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker", true)!.GetProperty("WorkerGate", Methods)!.GetValue(null)!;
        using var lastFrame = new FrameProbe(landscape);
        await gate.WaitAsync();
        try
        {
            Update(landscape); await Task.Delay(20); AssertWindowAlive(handle);
            Update(portrait); await Task.Delay(20); AssertWindowAlive(handle);
            Update(landscape); await Task.Delay(20); AssertWindowAlive(handle);
            Update(tall); await Task.Delay(20); AssertWindowAlive(handle);
            Update(landscape); await Task.Delay(100); AssertWindowAlive(handle);
        }
        finally { gate.Release(); }
        var latest = await lastFrame.Ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Check(latest.Fits, "Rapid 20ms portrait/landscape ABA updates finish with a fitted final image.");
        Check(SameSize(latest.Logical, manual), "Rapid updates retain the manual normal-photo frame for the final normal photograph.");
        await Task.Delay(250);
        Check((string?)Field("_currentPath") == landscape.Path, "Obsolete work cannot replace the final selected path.");
        AssertOriginal(landscape); AssertWindowAlive(handle); AssertFits("The final rapid-update image stays fitted after old callbacks settle.");
        Check(_hides == 0 && _shows == 0 && _visibilityDrops == 0, "Image navigation never hides/shows or recreates the preview window.");

        _track = false; _window.HidePreview(); await Task.Delay(40);
        await ShowAsync(portrait); await SettleAsync();
        Check(_window.Width <= SystemParameters.WorkArea.Width && _window.Height <= SystemParameters.WorkArea.Height,
            "Reopening a portrait image still respects the work area.");
        AssertOriginal(portrait); AssertFits("Reopened portrait image is fully fitted.");
        Check(SameSize(LogicalBounds(), firstPortrait), "Hide ends the sizing session, so reopening chooses a fresh natural portrait frame.");
        Check(Errors.Count == 0, "No asynchronous WPF errors occurred.");
    }

    private static async Task ShowAsync(Fixture fixture)
    {
        using var probe = new FrameProbe(fixture);
        var loading = (Task)Invoke("ShowPreviewAsync", fixture.Path, true, false, false, false)!;
        await loading.WaitAsync(TimeSpan.FromSeconds(20));
        await probe.Ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static async Task<Frame> UpdateAndFrameAsync(Fixture fixture)
    {
        using var probe = new FrameProbe(fixture); Update(fixture);
        return await probe.Ready.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static async Task<Rect> TransitionAsync(Fixture fixture, IntPtr expectedHandle)
    {
        var before = LogicalBounds();
        var first = await UpdateAndFrameAsync(fixture);
        Check(first.Handle == expectedHandle, $"First {fixture.Name} frame keeps the same HWND.");
        Check(first.Fits, $"First {fixture.Name} frame fits inside its viewport. {first.Diagnostics}");
        AssertCenteredAndClamped(before, first.Logical, fixture.Name);
        AssertOriginal(fixture); AssertWindowAlive(expectedHandle);
        await SettleAsync(); AssertFits($"Settled {fixture.Name} image remains fitted.");
        Check(Bounds().Equals(first.Bounds), $"No late native resize follows the first {fixture.Name} frame.");
        return LogicalBounds();
    }

    private static void Update(Fixture fixture) => Invoke("UpdatePreviewFromExplorer", fixture.Path);
    private static object? Invoke(string method, params object[] arguments) => typeof(MainWindow).GetMethod(method, Methods)!.Invoke(_window, arguments);
    private static object? Field(string name) => typeof(MainWindow).GetField(name, Methods)!.GetValue(_window);
    private static T Control<T>(string name) where T : FrameworkElement => (T)_window!.FindName(name);
    private static IntPtr Handle() => new WindowInteropHelper(_window!).Handle;
    private static Native.Rect Bounds() { if (!Native.GetWindowRect(Handle(), out var rect)) throw new InvalidOperationException("No native test bounds."); return rect; }
    private static Rect LogicalBounds() => new(_window!.Left, _window.Top, _window.Width, _window.Height);

    private static void AssertWindowAlive(IntPtr handle) =>
        Check(Handle() == handle && Native.IsWindowVisible(handle), "Current HWND remains unchanged and visible.");

    private static bool SameSize(Rect a, Rect b) => Math.Abs(a.Width - b.Width) <= 0.6 && Math.Abs(a.Height - b.Height) <= 0.6;
    private static void AssertCenteredAndClamped(Rect before, Rect after, string name)
    {
        var area = SystemParameters.WorkArea;
        var left = Math.Clamp(before.Left + before.Width / 2 - after.Width / 2,
            area.Left, Math.Max(area.Left, area.Right - after.Width));
        var top = Math.Clamp(before.Top + before.Height / 2 - after.Height / 2,
            area.Top, Math.Max(area.Top, area.Bottom - after.Height));
        Check(Math.Abs(after.Left - left) <= 1 && Math.Abs(after.Top - top) <= 1,
            $"{name}: resizing preserves the previous center, with work-area clamping.");
        Check(after.Left >= area.Left - 1 && after.Top >= area.Top - 1 &&
            after.Right <= area.Right + 1 && after.Bottom <= area.Bottom + 1,
            $"{name}: adapted window remains inside the work area.");
    }

    private static void AssertNoUpscale()
    {
        var image = Control<Image>("PreviewImage");
        Check(image.ActualWidth <= (double)Field("_imageNaturalWidth")! + 0.6 &&
            image.ActualHeight <= (double)Field("_imageNaturalHeight")! + 0.6 &&
            (double)Field("_imageZoom")! <= 1.0001, "Compact images keep native detail without automatic upscaling.");
    }

    private static void Capture(string name)
    {
        var content = (FrameworkElement)_window!.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(Output, name)); encoder.Save(file);
    }

    private static bool Fits()
    {
        var image = Control<Image>("PreviewImage"); var viewport = Control<ScrollViewer>("ImageScrollViewer");
        return viewport.ViewportWidth > 1 && viewport.ViewportHeight > 1 && image.ActualWidth > 0 && image.ActualHeight > 0 &&
            image.ActualWidth <= viewport.ViewportWidth - 44 + 1.5 && image.ActualHeight <= viewport.ViewportHeight - 108 + 1.5;
    }
    private static void AssertFits(string description) => Check(Fits(), description);
    private static void AssertOriginal(Fixture fixture)
    {
        var source = (BitmapSource)Control<Image>("PreviewImage").Source;
        Check(source.IsFrozen && source.PixelWidth == fixture.Width && source.PixelHeight == fixture.Height,
            $"{fixture.Name}: original full-resolution frozen bitmap remains available.");
        var pixel = new byte[4]; source.CopyPixels(new Int32Rect(fixture.Width / 2, fixture.Height / 2, 1, 1), pixel, 4, 0);
        Check(pixel.SequenceEqual(new[] { fixture.Color.B, fixture.Color.G, fixture.Color.R, (byte)255 }),
            $"{fixture.Name}: requested image has its exact original pixels.");
    }

    private static async Task SettleAsync()
    {
        _window!.UpdateLayout();
        await _window.Dispatcher.InvokeAsync(() => _window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
        await Task.Delay(50);
    }

    private static Fixture Png(string directory, string name, int width, int height, Color color)
    {
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        { pixels[index] = color.B; pixels[index + 1] = color.G; pixels[index + 2] = color.R; pixels[index + 3] = 255; }
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(source));
        var path = Path.Combine(directory, name); using (var file = File.Create(path)) encoder.Save(file);
        return new Fixture(path, name, width, height, color);
    }
    private static void Check(bool success, string description)
    { if (!success) throw new InvalidOperationException("FAIL: " + description); Checks.Add(description); Console.WriteLine("PASS: " + description); }
    private sealed record Fixture(string Path, string Name, int Width, int Height, Color Color);
    private sealed record Frame(IntPtr Handle, Native.Rect Bounds, Rect Logical, bool Fits, string Diagnostics);

    private sealed class FrameProbe : IDisposable
    {
        private readonly Fixture _fixture;
        internal TaskCompletionSource<Frame> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal FrameProbe(Fixture fixture) { _fixture = fixture; CompositionTarget.Rendering += Render; }
        private void Render(object? sender, EventArgs e)
        {
            if (_window is not { IsVisible: true } || !Native.IsWindowVisible(Handle()) ||
                (string?)Field("_currentPath") != _fixture.Path || !Control<Grid>("ImageView").IsVisible ||
                Control<Image>("PreviewImage").Source is not BitmapSource image ||
                image.PixelWidth != _fixture.Width || image.PixelHeight != _fixture.Height) return;
            var displayed = Control<Image>("PreviewImage"); var viewport = Control<ScrollViewer>("ImageScrollViewer");
            var diagnostics = $"image={displayed.ActualWidth:F2}x{displayed.ActualHeight:F2}; requested={displayed.Width:F2}x{displayed.Height:F2}; viewport={viewport.ViewportWidth:F2}x{viewport.ViewportHeight:F2}; window={_window.Width:F2}x{_window.Height:F2}; zoom={Field("_imageZoom")}.";
            Ready.TrySetResult(new Frame(Handle(), Bounds(), LogicalBounds(), Fits(), diagnostics));
        }
        public void Dispose() => CompositionTarget.Rendering -= Render;
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr window, out Rect rect);
        [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr window);
    }
}
