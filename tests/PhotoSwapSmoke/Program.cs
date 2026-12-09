using System.Diagnostics;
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
using Color = System.Windows.Media.Color;
using Image = System.Windows.Controls.Image;

internal static class Program
{
    private const BindingFlags Methods = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly string Output = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../artifacts"));
    private static readonly List<string> Checks = new(), Errors = new();
    private static MainWindow? _window;
    private static int _exit, _hides, _shows, _visibilityDrops;
    private static bool _track;

    [STAThread]
    private static int Main()
    {
        Directory.CreateDirectory(Output);
        var application = new App(); application.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", Methods)!;
        application.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), application, startup);
        application.DispatcherUnhandledException += (_, error) =>
        { Errors.Add(error.Exception.ToString()); error.Handled = true; _exit = 1; };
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
                Console.WriteLine($"Photo swap: {Checks.Count} checks; errors={Errors.Count}");
                application.Shutdown(); Dispatcher.ExitAllFrames();
            }
        }));
        Dispatcher.Run(); return _exit;
    }

    private static async Task RunAsync(App app)
    {
        var directory = Path.Combine(Output, "fixtures", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        var a = Png(directory, "displayed-a.png", 640, 400, Color.FromRgb(192, 60, 35));
        var b = Png(directory, "pending-b.png", 400, 640, Color.FromRgb(32, 99, 173));
        var c = Png(directory, "latest-c.png", 800, 300, Color.FromRgb(30, 180, 90));
        var corrupt = Path.Combine(directory, "invalid-selected.png"); File.WriteAllText(corrupt, "Original invalid PNG fixture.");
        var text = Path.Combine(directory, "selected-text.txt"); File.WriteAllText(text, "Synthetic text after a pending photo: TEXT-SENTINEL.");
        _window = new MainWindow(); app.MainWindow = _window;
        _window.IsVisibleChanged += (_, changed) => { if (_track && !(bool)changed.NewValue) _visibilityDrops++; };
        _window.SourceInitialized += (_, _) => HwndSource.FromHwnd(Handle())?.AddHook(
            (IntPtr handle, int message, IntPtr wparam, IntPtr lparam, ref bool handled) =>
            { if (_track && message == 0x0018) { if (wparam == IntPtr.Zero) _hides++; else _shows++; } return IntPtr.Zero; });
        await ShowAsync(a);
        var handle = Handle(); _track = true;
        AssertOriginal(a); AssertNoAnimations("Initial image opening");
        var gate = (SemaphoreSlim)typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker", true)!.GetProperty("WorkerGate", Methods)!.GetValue(null)!;

        // A genuine pending decode must leave the complete old presentation intact.
        var sourceA = Source(); ClearCache();
        using (var commit = new AtomicCommit(sourceA, a.Name, b))
        {
            await gate.WaitAsync();
            try
            {
                using var pending = new Continuity(sourceA, a.Name);
                Update(b.Path); await pending.AtLeastFramesAsync(3);
                Check(CurrentPath() == b.Path, "Explorer's newly selected path is tracked while the old photo remains on screen.");
                Check(Control<TextBlock>("FileMetaText").Text.Contains(b.Name, StringComparison.Ordinal),
                    "Pending metadata identifies the next filename without relabeling the displayed old photo.");
                pending.AssertClean("Pending B retains A in every composition frame.");
                AssertRenderedPixel(a.Color);
                Capture("retained-a-while-b-pending.png");
            }
            finally { gate.Release(); }
            await commit.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
            commit.AssertClean("A is replaced by a coherent B image/header pair, with no intermediate blank frame.");
        }
        AssertOriginal(b); AssertNoAnimations("Direct replacement"); AssertAlive(handle);

        // Zoom/pan does not need to be reset until new pixels are ready.
        Invoke("SetImageZoom", 1d, null!); await SettleAsync();
        var scroll = Control<ScrollViewer>("ImageScrollViewer");
        scroll.ScrollToHorizontalOffset(50); scroll.ScrollToVerticalOffset(50); await SettleAsync();
        var oldSource = Source(); ClearCache();
        using (var lastCommit = new AtomicCommit(oldSource, b.Name, c))
        {
            await gate.WaitAsync();
            try
            {
                using var pending = new Continuity(oldSource, b.Name);
                Update(a.Path); await Task.Delay(20); Update(c.Path);
                await pending.AtLeastFramesAsync(3);
                pending.AssertClean("Canceled intermediate A never clears or replaces the old displayed B.");
                Check(CurrentPath() == c.Path, "Rapid requests retain the final selected path.");
            }
            finally { gate.Release(); }
            await lastCommit.Ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await Task.Delay(200);
            lastCommit.AssertClean("Rapid A→C preparation commits only the latest C, without exposing intermediate A.");
        }
        AssertOriginal(c); AssertAlive(handle); AssertNoAnimations("Rapid replacement");
        Check((bool)Field("_imageFitMode")! && scroll.HorizontalOffset <= 1 && scroll.VerticalOffset <= 1,
            "The newly committed photo returns to fit and clears the previous pan offsets.");

        // Error fallback must end old-photo retention and identify the failed selection.
        var sourceC = Source(); ClearCache();
        await gate.WaitAsync();
        try
        {
            using var pending = new Continuity(sourceC, c.Name);
            Update(corrupt); await pending.AtLeastFramesAsync(3);
            pending.AssertClean("An invalid pending photo still retains the previous ready photo until its result is known.");
        }
        finally { gate.Release(); }
        await WaitAsync(() => Control<FrameworkElement>("ErrorView").IsVisible, "error view");
        Check(Control<TextBlock>("FileNameText").Text == Path.GetFileName(corrupt), "Error header identifies the failed selected file.");
        Check(!Control<Grid>("ImageView").IsVisible && Control<Image>("PreviewImage").Source is null,
            "An error does not leave a stale old photo visible or referenced by the image control.");
        Check(CurrentPath() == corrupt, "The error belongs to the latest selected path.");

        // Leaving the photo family uses its normal view rather than retaining stale pixels.
        await UpdateReadyAsync(a);
        var sourceBeforeText = Source();
        ClearCache(); await gate.WaitAsync();
        try
        {
            Update(b.Path); await Task.Delay(120);
            Check(ReferenceEquals(SourceOrNull(), sourceBeforeText) && Control<TextBlock>("FileNameText").Text == a.Name,
                "A pending photo preserves the existing source and filename before a text selection.");
            Update(text); await Task.Delay(40);
            Check(!Control<Grid>("ImageView").IsVisible, "A non-image selection stops retaining the previous photograph.");
        }
        finally { gate.Release(); }
        await WaitAsync(() => Control<FrameworkElement>("TextView").IsVisible &&
            Control<TextBox>("PreviewText").Text.Contains("TEXT-SENTINEL", StringComparison.Ordinal), "text content");
        await Task.Delay(150);
        Check(CurrentPath() == text && Control<TextBlock>("FileNameText").Text == Path.GetFileName(text),
            "A canceled photo cannot overwrite the selected text's header or content.");
        AssertAlive(handle);
        Check(_hides == 0 && _shows == 0 && _visibilityDrops == 0,
            "Replacing photos and leaving the image view never hides/shows or recreates the preview window.");

        // Explicit Hide cancels pending retained work; reopening is still immediate/static.
        await UpdateReadyAsync(a); ClearCache(); _track = false;
        await gate.WaitAsync();
        try
        {
            Update(b.Path); await Task.Delay(120); _window.HidePreview();
            Check(!_window.IsVisible && SourceOrNull() is null, "Hiding clears the retained photo and hides its native host.");
        }
        finally { gate.Release(); }
        await Task.Delay(200);
        Check(!_window.IsVisible && SourceOrNull() is null, "Canceled pending work cannot restore content after Hide.");
        await ShowAsync(a); AssertOriginal(a); AssertNoAnimations("Reopening");
        Check(Handle() == handle, "Reopening preserves the same native preview host.");
        Check(Errors.Count == 0, "No asynchronous WPF errors occurred.");
    }

    private static async Task ShowAsync(Fixture fixture)
    {
        var task = (Task)Invoke("ShowPreviewAsync", fixture.Path, true, false, false, false)!;
        await task.WaitAsync(TimeSpan.FromSeconds(15));
        await WaitReadyAsync(fixture); await SettleAsync();
    }
    private static async Task UpdateReadyAsync(Fixture fixture)
    { Update(fixture.Path); await WaitReadyAsync(fixture); await SettleAsync(); }
    private static Task WaitReadyAsync(Fixture fixture) => WaitAsync(() => CurrentPath() == fixture.Path &&
        Control<Grid>("ImageView").IsVisible && Control<TextBlock>("FileNameText").Text == fixture.Name &&
        SourceOrNull() is { } bitmap && bitmap.PixelWidth == fixture.Width && bitmap.PixelHeight == fixture.Height, fixture.Name);
    private static void Update(string path) => Invoke("UpdatePreviewFromExplorer", path);
    private static object? Invoke(string method, params object[] arguments) => typeof(MainWindow).GetMethod(method, Methods)!.Invoke(_window, arguments);
    private static object? Field(string name) => typeof(MainWindow).GetField(name, Methods)!.GetValue(_window);
    private static string? CurrentPath() => (string?)Field("_currentPath");
    private static T Control<T>(string name) where T : FrameworkElement => (T)_window!.FindName(name);
    private static BitmapSource? SourceOrNull() => Control<Image>("PreviewImage").Source as BitmapSource;
    private static BitmapSource Source() => SourceOrNull() ?? throw new InvalidOperationException("Expected a visible photo source.");
    private static IntPtr Handle() => new WindowInteropHelper(_window!).Handle;
    private static void ClearCache()
    {
        var cache = typeof(App).Assembly.GetType("QuickPreview.RenderedPreviewCache", true)!;
        cache.GetMethod("Clear", Methods)!.Invoke(cache.GetField("Shared", Methods)!.GetValue(null), null);
    }
    private static void AssertAlive(IntPtr handle) => Check(Handle() == handle && Native.IsWindowVisible(handle), "The same native preview remains visible.");
    private static void AssertOriginal(Fixture fixture)
    {
        var bitmap = Source(); var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(bitmap.PixelWidth / 2, bitmap.PixelHeight / 2, 1, 1), pixel, 4, 0);
        Check(bitmap.IsFrozen && bitmap.PixelWidth == fixture.Width && bitmap.PixelHeight == fixture.Height &&
            pixel.SequenceEqual(new[] { fixture.Color.B, fixture.Color.G, fixture.Color.R, (byte)255 }), fixture.Name + ": exact full-resolution frozen pixels.");
    }
    private static bool NoAnimations() => new UIElement[] { _window!, Control<Border>("HeaderChrome"), Control<Border>("BottomToolbar"), Control<Image>("PreviewImage") }
        .All(element => !element.HasAnimatedProperties && element.Opacity == 1 &&
            (element.RenderTransform is not TranslateTransform translate || (!translate.HasAnimatedProperties && translate.X == 0 && translate.Y == 0)));
    private static void AssertNoAnimations(string phase) => Check(NoAnimations(), phase + " has no fade/slide or active animation clock.");
    private static void AssertRenderedPixel(Color expected)
    {
        var image = Control<Image>("PreviewImage");
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(image.ActualWidth), (int)Math.Ceiling(image.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(image); var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(bitmap.PixelWidth / 2, bitmap.PixelHeight / 2, 1, 1), pixel, 4, 0);
        Check(Math.Abs(pixel[0] - expected.B) <= 1 && Math.Abs(pixel[1] - expected.G) <= 1 && Math.Abs(pixel[2] - expected.R) <= 1 && pixel[3] == 255,
            "The retained Image control actually renders the previous photo's pixels.");
    }
    private static void Capture(string name)
    {
        var content = (FrameworkElement)_window!.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(Output, name)); encoder.Save(file);
    }
    private static async Task SettleAsync()
    { _window!.UpdateLayout(); await _window.Dispatcher.InvokeAsync(() => _window.UpdateLayout(), DispatcherPriority.ApplicationIdle); await Task.Delay(40); }
    private static async Task WaitAsync(Func<bool> ready, string phase)
    { var clock = Stopwatch.StartNew(); while (!ready()) { if (clock.ElapsedMilliseconds > 15000) throw new TimeoutException(phase); await Task.Delay(10); } }
    private static void Check(bool success, string message)
    { if (!success) throw new InvalidOperationException("FAIL: " + message); Checks.Add(message); Console.WriteLine("PASS: " + message); }
    private sealed record Fixture(string Path, string Name, int Width, int Height, Color Color);
    private static Fixture Png(string directory, string name, int width, int height, Color color)
    {
        var pixels = new byte[width * height * 4]; for (var index = 0; index < pixels.Length; index += 4)
        { pixels[index] = color.B; pixels[index + 1] = color.G; pixels[index + 2] = color.R; pixels[index + 3] = 255; }
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(source)); var path = Path.Combine(directory, name);
        using (var output = File.Create(path)) encoder.Save(output); return new Fixture(path, name, width, height, color);
    }

    private sealed class Continuity : IDisposable
    {
        private readonly BitmapSource _old;
        private readonly string _name;
        private readonly List<string> _violations = new();
        private int _frames;
        internal Continuity(BitmapSource old, string name) { _old = old; _name = name; CompositionTarget.Rendering += Render; }
        private void Render(object? sender, EventArgs e)
        {
            _frames++;
            if (_window is not { IsVisible: true } || !Control<Grid>("ImageView").IsVisible || Control<Grid>("LoadingView").IsVisible ||
                !ReferenceEquals(SourceOrNull(), _old) || Control<TextBlock>("FileNameText").Text != _name || !NoAnimations())
                _violations.Add("A pending composition frame changed/cleared the old image/header or animated its presentation.");
        }
        internal Task AtLeastFramesAsync(int count) => WaitAsync(() =>
        { _window!.InvalidateVisual(); return _frames >= count; }, "held-gate composition frames");
        internal void AssertClean(string message) => Check(_frames >= 1 && _violations.Count == 0, message + ( _violations.Count == 0 ? "" : " " + _violations[0]));
        public void Dispose() => CompositionTarget.Rendering -= Render;
    }
    private sealed class AtomicCommit : IDisposable
    {
        private readonly BitmapSource _old;
        private readonly string _oldName;
        private readonly Fixture _next;
        private readonly List<string> _violations = new();
        internal TaskCompletionSource<bool> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal AtomicCommit(BitmapSource old, string oldName, Fixture next)
        { _old = old; _oldName = oldName; _next = next; CompositionTarget.Rendering += Render; }
        private void Render(object? sender, EventArgs e)
        {
            if (_window is not { IsVisible: true }) { _violations.Add("A commit frame hid its preview."); return; }
            var source = SourceOrNull(); var title = Control<TextBlock>("FileNameText").Text;
            var old = ReferenceEquals(source, _old) && title == _oldName;
            var next = source is not null && !ReferenceEquals(source, _old) && title == _next.Name && source.PixelWidth == _next.Width && source.PixelHeight == _next.Height;
            if ((!old && !next) || !Control<Grid>("ImageView").IsVisible || Control<Grid>("LoadingView").IsVisible || !NoAnimations())
                _violations.Add("An image replacement exposed a blank, mismatched, stale or animated composition frame.");
            if (next) Ready.TrySetResult(true);
        }
        internal void AssertClean(string message) => Check(Ready.Task.IsCompletedSuccessfully && _violations.Count == 0, message + (_violations.Count == 0 ? "" : " " + _violations[0]));
        public void Dispose() => CompositionTarget.Rendering -= Render;
    }
    private static class Native
    { [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr window); }
}
