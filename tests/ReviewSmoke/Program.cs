using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuickPreview;

internal static partial class Program
{
    private static MainWindow window = null!;
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly string Output = Path.Combine(AppContext.BaseDirectory, "offscreen");
    private static int checks;
    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, Flags)!;
    private static object? Invoke(string name, params object?[] values) =>
        typeof(MainWindow).GetMethod(name, Flags)!.Invoke(window, values);
    private static T Element<T>(string name) where T : FrameworkElement => (T)window.FindName(name);
    private static void Check(bool success, string message)
    {
        if (!success) throw new InvalidOperationException(message);
        checks++;
    }

    [STAThread]
    private static int Main()
    {
        var exit = 1;
        var args = Environment.GetCommandLineArgs();
        var folder = Array.IndexOf(args, "--jpg-folder");
        var models = Array.IndexOf(args, "--stl-folder");
        var measure = args.Contains("--resources");
        if (models == args.Length - 1 || (models >= 0 && (measure || folder >= 0)))
        {
            Console.Error.WriteLine("Expected --stl-folder <directory> [--paint]");
            return 1;
        }
        if ((measure && folder < 0) || folder == args.Length - 1)
        {
            Console.Error.WriteLine("Expected --jpg-folder <directory> [--full] [--cold] [--paint] [--resources]");
            return 1;
        }
        if (measure || models >= 0) Environment.SetEnvironmentVariable("QUICKPREVIEW_DEBUG_LOGS", null);
#if DEBUG
        else if (folder < 0) Environment.SetEnvironmentVariable("QUICKPREVIEW_DEBUG_LOGS", "1");
#endif
        using var resources = measure ? new JpegResources() : null;
        // Isolate only the profile. Creating the WebView2 environment here would
        // bypass QuickPreview's loader setup on first use and after idle.
        Environment.SetEnvironmentVariable("WEBVIEW2_USER_DATA_FOLDER",
            Path.Combine(Output, models >= 0 ? "TimingProfile" : "BrowserProfile"));
        var app = new App();
        app.InitializeComponent();
        var startup = typeof(App).GetMethod("App_OnStartup", Flags)!;
        app.Startup -= (StartupEventHandler)Delegate.CreateDelegate(typeof(StartupEventHandler), app, startup);
        app.Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                window = new MainWindow();
                app.MainWindow = window;
                window.IsVisibleChanged += (_, e) =>
                {
                    if (e.NewValue is true) throw new InvalidOperationException("The test window must remain hidden.");
                };
                if (models >= 0) await CheckStlSpeedAsync(args[models + 1]);
                else if (folder >= 0)
                {
                    resources?.Sample("start");
                    await CheckJpegNavigationAsync(args[folder + 1], resources);
                    if (resources is not null) await resources.CheckIdleAsync();
                }
                else await RunAsync();
                Console.WriteLine($"PASS {checks} review checks without activation, real Shell actions or clipboard access.");
                exit = 0;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally
            {
                if (window is not null)
                {
                    window.HidePreview();
                    Invoke("StopOriginLifetimeMonitoring");
                    foreach (var name in new[] { "ModelWebView", "PdfWebView", "SpreadsheetWebView", "VideoWebView" })
                        (window.FindName(name) as IDisposable)?.Dispose();
                }
                app.Shutdown();
                Dispatcher.ExitAllFrames();
            }
        }));
        Dispatcher.Run();
        return exit;
    }

    private static async Task CheckStlSpeedAsync(string folder)
    {
        // Measure the normal hidden preparation path. Do not capture pixels or print paths.
        var paint = Environment.GetCommandLineArgs().Contains("--paint");
        var files = new DirectoryInfo(folder).EnumerateFiles("*.stl")
            .Where(file => file.Length is > 84 and < 16_000_000 &&
                (file.Attributes & (FileAttributes.Offline | FileAttributes.ReparsePoint)) == 0)
            .OrderByDescending(file => file.Length).Take(6).ToArray();
        Check(files.Length >= 3, "Need three local STL inputs");
        var clock = new Stopwatch();
        var times = new Dictionary<string, List<long>>();
        var frames = new Dictionary<string, List<long>>();
        var triangleCounts = new Dictionary<int, int>();
        async Task Open(int index, string mode)
        {
            var path = files[index].FullName;
            clock.Restart();
            await Prepare(path);
            var elapsed = clock.ElapsedMilliseconds;
            Check(!window.IsVisible && View() == "ModelView" && Displayed() == path,
                "Unexpected STL result " + index + " " + View() + " " + Element<TextBlock>("ErrorText").Text);
            var view = Element<Microsoft.Web.WebView2.Wpf.WebView2CompositionControl>("ModelWebView");
            var core = view.CoreWebView2;
            if (paint)
            {
                // Animation frames are paused in a hidden window. Force just one
                // real fit/render and wait for WebGL in the test process only.
                var painted = await core.ExecuteScriptAsync(@"(() => {
                    const n = window.quickPreviewModel.viewer.GetViewer();
                    const viewport = document.getElementById('viewport');
                    OV.Viewer.prototype.ResizeRenderer.call(n, viewport.clientWidth, viewport.clientHeight);
                    const sphere = n.GetBoundingSphere(() => true);
                    n.FitSphereToWindow(sphere, false);
                    n.AdjustClippingPlanesToSphere(sphere);
                    OV.Viewer.prototype.Render.call(n);
                    const gl = n.renderer.getContext();
                    gl.finish();
                    return !gl.isContextLost() && n.canvas.width > 1 && n.canvas.height > 1 &&
                        n.renderer.info.render.triangles > 0;
                })()").WaitAsync(TimeSpan.FromSeconds(5));
                Check(painted == "true", "No WebGL frame");
                if (!frames.ContainsKey(mode)) frames[mode] = new();
                frames[mode].Add(clock.ElapsedMilliseconds);
            }
            var metrics = await core.ExecuteScriptAsync(@"(() => {
                const q = window.quickPreviewModel;
                const f = performance.getEntriesByType('resource').filter(r=>r.name.includes('/models/')).pop();
                return [q?.triangles,Math.round(performance.now()),Math.round(f?.startTime),Math.round(f?.responseEnd)];
            })()");
            Console.WriteLine($"{mode} index={index} size={files[index].Length} ms={elapsed} pid={core.BrowserProcessId} [triangles,pageAge,fetchStart,fetchEnd]={metrics}");
            using var values = System.Text.Json.JsonDocument.Parse(metrics);
            var triangles = values.RootElement[0].GetInt32();
            Check(triangles > 0 && (triangleCounts.TryAdd(index, triangles) || triangleCounts[index] == triangles),
                "Missing or inconsistent STL geometry");
            if (!times.ContainsKey(mode)) times[mode] = new();
            times[mode].Add(elapsed);
            await Task.Delay(170);
        }
        await Open(0, "cold");
        for (int i = 1; i < files.Length; i++) await Open(i, "switch");
        for (int i = 0; i < files.Length; i++)
        {
            window.HidePreview();
            await Task.Delay(450);
            await Open(i, "reopen");
        }
        for (int i = 0; i < 3; i++)
        {
            window.HidePreview();
            await Task.Delay(450);
            await Open(files.Length - 1, "same");
        }
        static string Summary(List<long> samples, string medianLabel, string maxLabel)
        {
            samples.Sort();
            var middle = samples.Count / 2;
            var median = (samples[(samples.Count - 1) / 2] + samples[middle]) / 2d;
            return $"{medianLabel}={median} {maxLabel}={samples[^1]}";
        }
        foreach (var (mode, list) in times)
        {
            var timing = Summary(list, "median", "max");
            if (paint) timing += " " + Summary(frames[mode], "frameMedian", "frameMax");
            Console.WriteLine($"{mode} {timing}");
        }
    }

    private static Task Prepare(string path, string? other = null) =>
        ((Task)Invoke("LoadRequestAsync", path, true, false, false, false, other, true)!).WaitAsync(TimeSpan.FromSeconds(15));

    private static async Task CheckJpegNavigationAsync(string directory, JpegResources? resources)
    {
        // Decode in the hidden WPF host. No pixel capture, Explorer, input or path logging.
        var files = Directory.EnumerateFiles(directory, "*.jpg").OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Take(Environment.GetCommandLineArgs().Contains("--full") ? 500 : 24).ToArray();
        Check(files.Length >= 12, "Need at least twelve local JPEG fixtures");
        var backend = typeof(MainWindow).Assembly.GetType("QuickPreview.RustPreviewBackend")!;
        var warm = backend.GetMethod("TryPrefetchImageAsync", Flags)!;
        var cache = typeof(MainWindow).Assembly.GetType("QuickPreview.RenderedPreviewCache")!;
        var shared = cache.GetField("Shared", Flags)!.GetValue(null);
        Task Select(int index) => ((Task)Invoke("LoadRequestAsync", files[index], false, false, true, false, null, true)!)
            .WaitAsync(TimeSpan.FromSeconds(25));
        var args = Environment.GetCommandLineArgs();
        var cold = args.Contains("--cold");
        var target = args.Contains("--paint") ? new RenderTargetBitmap(900, 600, 96, 96, PixelFormats.Pbgra32) : null;
        var painted = new List<long>();
        var timings = new List<long>();
        var memory = new List<long>();
        for (var i = 0; i < files.Length; i++)
        {
            using var cancel = new CancellationTokenSource();
            Task? pending = null;
            var delay = cold || i < 3 ? 0 : (i % 4) switch { 0 => 20, 1 => 95, 2 => 400, _ => 0 };
            if (delay > 0)
            {
                var policy = typeof(MainWindow).Assembly.GetType("QuickPreview.PreviewDecodePriority")!;
                Check((bool)policy.GetMethod("TryRegisterBackground", Flags)!.Invoke(null, new object[] { cancel })!, "Register idle prefetch");
                pending = (Task)warm.Invoke(null, new object[] { "native-image", files[i], cancel.Token })!;
                Field("_imagePrefetchCancellation").SetValue(window, cancel);
                Field("_prefetchTarget").SetValue(window, files[i]);
                Field("_prefetchDecode").SetValue(window, pending);
                await Task.Delay(delay);
            }
            var elapsed = Stopwatch.StartNew();
            var hit = (bool)cache.GetMethod("HasCandidate", Flags)!.Invoke(shared, new object[] { files[i] })!;
            await Select(i);
            timings.Add(elapsed.ElapsedMilliseconds);
            if (target is not null)
            {
                var image = (BitmapSource)Element<Image>("PreviewImage").Source;
                var visual = new DrawingVisual();
                RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
                var scale = Math.Min(target.Width / image.Width, target.Height / image.Height);
                using (var draw = visual.RenderOpen())
                    draw.DrawImage(image, new Rect(0, 0, image.Width * scale, image.Height * scale));
                target.Render(visual);
                painted.Add(elapsed.ElapsedMilliseconds);
            }
            elapsed.Stop();
            if (pending is not null)
            {
                try { await pending.WaitAsync(TimeSpan.FromSeconds(4)); }
                catch (OperationCanceledException) { }
            }
            using var process = Process.GetCurrentProcess();
            memory.Add(process.PrivateMemorySize64 / 1048576);
            Console.WriteLine($"JPEG #{i + 1} prep={timings[^1]}ms total={elapsed.ElapsedMilliseconds}ms handles={process.HandleCount} working={process.WorkingSet64 / 1048576}MiB speculativeLead={delay}ms cached={hit} view={View()}");
            Check(View() == "ImageView" && Displayed() == files[i] && !window.IsVisible, "JPEG request did not match");
            resources?.Track(i + 1, i + 1 == files.Length);
            await Task.Delay(170);
        }
        var sorted = timings.Skip(1).OrderBy(value => value).ToArray();
        Console.WriteLine($"Summary: {files.Length} JPEG first={timings[0]}ms rest p50={sorted[sorted.Length/2]}ms p95={sorted[(int)(sorted.Length*0.95)]}ms max={sorted[^1]}ms, peak sampled private={memory.Max()}MiB, final={memory[^1]}MiB");
        if (target is not null)
        {
            var total = painted.Skip(1).OrderBy(value => value).ToArray();
            Console.WriteLine($"Including offscreen render: first={painted[0]}ms rest p50={total[total.Length/2]}ms p95={total[(int)(total.Length*0.95)]}ms max={total[^1]}ms");
        }
        var burst = new List<Task>();
        for (var i = 0; i < 16; i++)
        {
            burst.Add(Select(i % files.Length));
            await Task.Delay(57);
        }
        var latest = Stopwatch.StartNew();
        await Task.WhenAll(burst);
        Console.WriteLine($"Burst: last settled in {latest.ElapsedMilliseconds}ms after 16 selections");
        Check(Displayed() == files[15 % files.Length] && View() == "ImageView" && !window.IsVisible, "Latest rapid JPEG");
        resources?.Track(files.Length + 16, true);
    }

    // Keep only weak references. The async navigation loop (and its offscreen
    // DrawingVisuals) must return before we check for surviving source pixels.
    private sealed class JpegResources : IDisposable
    {
        private readonly string temp = Path.Combine(Path.GetTempPath(), "qp-smoke-" + Guid.NewGuid().ToString("N"));
        private readonly FileSystemWatcher tempWatch, logWatch;
        private readonly List<WeakReference<BitmapSource>> frames = new();
        private readonly long initialLogs;
        private readonly object cache;
        private readonly PropertyInfo bytes;
        private int tempEvents, logEvents, errors;
        private long peakBytes;

        public JpegResources()
        {
            Directory.CreateDirectory(temp);
            Environment.SetEnvironmentVariable("TEMP", temp);
            Environment.SetEnvironmentVariable("TMP", temp);
            tempWatch = Watch(temp, "*", true, (_, e) =>
            {
                var name = e.Name ?? "";
                if (name.Split(Path.DirectorySeparatorChar).Contains("QuickPreview", StringComparer.OrdinalIgnoreCase) ||
                    Path.GetFileName(name).ToLowerInvariant() is ".active" or "preview.bgra" or "result.json")
                    Interlocked.Increment(ref tempEvents);
            });
            logWatch = Watch(AppContext.BaseDirectory, "preview-*.jsonl", false, (_, _) => Interlocked.Increment(ref logEvents));
            initialLogs = LogBytes();
            var type = typeof(MainWindow).Assembly.GetType("QuickPreview.RenderedPreviewCache")!;
            cache = type.GetField("Shared", Flags)!.GetValue(null)!;
            bytes = type.GetProperty("Bytes", Flags)!;
        }

        private FileSystemWatcher Watch(string directory, string filter, bool recursive, FileSystemEventHandler onChange)
        {
            var watcher = new FileSystemWatcher(directory, filter)
            {
                IncludeSubdirectories = recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
            };
            watcher.Created += onChange;
            watcher.Changed += onChange;
            watcher.Deleted += onChange;
            watcher.Renamed += (sender, e) => onChange(sender, e);
            watcher.Error += (_, _) => Interlocked.Increment(ref errors);
            watcher.EnableRaisingEvents = true;
            return watcher;
        }

        private static long LogBytes() => new DirectoryInfo(AppContext.BaseDirectory)
            .EnumerateFiles("preview-*.jsonl").Sum(file => file.Length);
        private long CacheBytes => (long)bytes.GetValue(cache)!;
        private int Live => frames.Count(reference => reference.TryGetTarget(out _));

        public void Track(int count, bool last)
        {
            frames.Add(new WeakReference<BitmapSource>((BitmapSource)Element<Image>("PreviewImage").Source));
            var size = CacheBytes;
            peakBytes = Math.Max(peakBytes, size);
            Check(size >= 0 && size <= 128L * 1024 * 1024, "Decoded image cache exceeded its budget");
            if (last || count % 20 == 0) Sample($"#{count}");
        }

        public void Sample(string stage)
        {
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"Resources {stage} private={process.PrivateMemorySize64 / 1048576}MiB " +
                $"working={process.WorkingSet64 / 1048576}MiB handles={process.HandleCount} live={Live}/{frames.Count} " +
                $"cacheBytes={CacheBytes} gc={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}");
        }

        public async Task CheckIdleAsync()
        {
            window.HidePreview();
            Sample("hidden");
            Check(!window.IsVisible && Element<Image>("PreviewImage").Source is null, "Hidden preview retained its source");
            await Task.Delay(TimeSpan.FromSeconds(35));
            Sample("idle-35s");
            var idleBytes = CacheBytes;
            Check(Live == 0, "Large shared bitmaps remain reachable after the idle trim");

            // Separate diagnostic only. No forced collections by the harness during navigation or idle.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(300);
            Sample("after-forced-GC");
            var logDelta = LogBytes() - initialLogs;
            Console.WriteLine($"Storage tempEvents={tempEvents} logEvents={logEvents} logDelta={logDelta} watcherErrors={errors} peakCacheBytes={peakBytes}");
            Check(errors == 0 && tempEvents == 0 && !Directory.Exists(Path.Combine(temp, "QuickPreview")),
                "JPEG navigation touched the temporary worker workspace or the watcher failed");
            Check(logEvents == 0 && logDelta == 0, "JPEG navigation wrote diagnostic logs");
            Check(peakBytes > 0 && idleBytes == 0, "Decoded image cache must be populated, then empty after idle");
            Check(Live == 0, "Source bitmaps survived cache eviction and final collection");
        }

        public void Dispose()
        {
            tempWatch.Dispose();
            logWatch.Dispose();
            try { Directory.Delete(temp); } // Only remove our own empty directory.
            catch (IOException) { }
        }
    }

    private static async Task RunAsync()
    {
#if !DEBUG
        Check(typeof(App).Assembly.GetType("QuickPreview.PreviewDebugLog") is null &&
            typeof(MainWindow).GetNestedType("DebugPreviewTiming", Flags) is null &&
            window.FindName("DebugTimingBadge") is null, "Release excludes debug logging and timing UI");
#endif
        var fixtures = Path.Combine(Output, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fixtures);
        var first = Path.Combine(fixtures, "a.png");
        var second = Path.Combine(fixtures, "b.png");
        var last = Path.Combine(fixtures, "c.png");
        WriteImage(first, Colors.SteelBlue);
        WriteImage(second, Colors.DarkOrange);
        WriteImage(last, Colors.Teal);
        var text = Path.Combine(fixtures, "Отчёт за декабрь — сводная таблица расходов.txt");
        File.WriteAllText(text, "Example document\nOne match\nTwo MATCH results");
        var csv = Path.Combine(fixtures, "test.csv");
        File.WriteAllText(csv, "Item,Quantity\nSteel,14\nWood,82\nGlass,98");
        var zip = Path.Combine(fixtures, "test.zip");
        using (var file = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            file.CreateEntry("nested/test.txt");
            file.CreateEntry("another.csv");
        }

        var coordinator = window.Preview;
        var a = coordinator.Begin(first, hidden: true, activateWindow: false, confirmExplorer: true);
        Check(!coordinator.Confirm(first), "Cannot confirm a preview still loading");
        var pendingToken = coordinator.Begin(second, hidden: true, activateWindow: false, confirmExplorer: true);
        var latest = coordinator.Begin(first, hidden: true, activateWindow: false, confirmExplorer: true);
        Check(a.IsCancellationRequested && pendingToken.IsCancellationRequested && !coordinator.Finish(a) &&
            coordinator.IsLoading, "A stale completion cannot finish a different request for the same path");
        Check(!coordinator.Finish(latest) && !coordinator.IsLoading && !coordinator.TryPresent() &&
            !coordinator.Confirm(second) && coordinator.Confirm(first) && !coordinator.Confirm(first),
            "Only the latest prepared selection may be confirmed, once");
        coordinator.Close();
        Check(latest.IsCancellationRequested && coordinator.RequestedPath is null &&
            !coordinator.PresentationPending, "Close cancels the last selection");

        await PreviewRoutingChecks.CheckAsync(fixtures, path => Prepare(path), View,
            () => Element<TextBox>("PreviewText").Text, Check);

        // Exercise the real preview pipeline with its reveal gate closed.
        await Prepare(text);
        Check(!window.IsVisible && View() == "TextView", "The first prepared file is still hidden");
#if DEBUG
        var now = Stopwatch.GetTimestamp();
        Invoke("DebugWaitForExplorer", now - Stopwatch.Frequency);
        Invoke("DebugTimingTimerTick", null, EventArgs.Empty);
        var badgeText = Element<TextBlock>("DebugTimingText");
        Check(badgeText.Text.Contains("Ожидание Проводника"), "Live selection timer remains visible while Explorer is slow");
        Invoke("DebugSelectionReadFinished");
        Check((bool)Invoke("DebugNoteExplorerSelection", first, now)!, "Record the observed arrow");
        await Prepare(first);
        Check(badgeText.Text.Contains("Проводник → сейчас") && badgeText.Text.Contains("до запроса"),
            "The live badge separates Shell time from preview preparation");
        RenderLayout("timing", "SearchFileButton", "RefreshFileButton", "PinFileButton", "RepresentationBar", "ClosePreviewButton");
        await Prepare(text);
#endif
        Invoke("OpenPreviewSearch");
        var input = Element<TextBox>("SearchBox");
        input.Text = "match";
        Invoke("RefreshPreviewSearch");
        var document = Element<TextBox>("PreviewText");
        Check(document.SelectedText == "match", "Ctrl+F finds the first match");
        Invoke("FindMatch", false);
        Check(document.SelectedText == "MATCH", "Next is case-insensitive");
        Invoke("FindMatch", true);
        Check(document.SelectedText == "match", "Previous wraps to earlier occurrences");
        string? copiedText = null;
        BitmapSource? copiedImage = null;
        Field("_copyText").SetValue(window, new Action<string>(value => copiedText = value));
        Field("_copyImage").SetValue(window, new Action<BitmapSource>(value => copiedImage = value));
        Invoke("CopyPreview", false);
        Check(copiedText == "match", "Copy uses only the selected text");
        Invoke("CopyPreview", true);
        Check(copiedText == text, "Copy path uses the displayed document");
        RenderLayout("search", "SearchBox", "PreviousMatch", "NextMatch", "CloseSearch");
        Invoke("CloseSearchOrHide");
        Check(Element<Border>("SearchPanel").Visibility == Visibility.Collapsed && document.Text.Length > 0,
            "Esc first closes search without hiding the file");
        Invoke("ShowTextContent", new string('x', 500000), "DOCX", false, true);
        Check(Element<TextBlock>("FileMetaText").Text.StartsWith("Показана часть"), "Truncation survives a full buffer");
        foreach (var (file, listName, query) in new[]
        {
            (csv, "TableRowsList", "wood"), (zip, "ArchiveEntriesList", "nested"), (fixtures, "FolderEntriesList", "b.png")
        })
        {
            await Prepare(file);
            var list = Element<ListView>(listName);
            var count = list.Items.Count;
            Invoke("OpenPreviewSearch");
            input.Text = query;
            Invoke("RefreshPreviewSearch");
            Check(count > 1 && list.Items.Count == 1, $"Filtered {listName} {count} {View()}");
            Invoke("ClosePreviewSearch");
            Check(list.Items.Count == count, "Closing restores the unfiltered list");
        }
        Check(!(bool)Invoke("IsSafeFolderChild", fixtures, "shortcut.lnk", CancellationToken.None)! &&
              !(bool)Invoke("IsSafeFolderChild", fixtures, "..\\file", CancellationToken.None)! &&
              (bool)Invoke("IsSafeFolderChild", fixtures, "a.png", CancellationToken.None)!, "Folder action only accepts plain files");
        var contents = Element<ListView>("FolderEntriesList");
        contents.SelectedItem = contents.Items.Cast<object>().Single(item =>
            (string?)item.GetType().GetProperty("Name")?.GetValue(item) == "a.png");
        RenderLayout("folder", "OpenFileButton", "BrowseButton", "RevealInFolderButton");
        await (Task)Invoke("BrowseSelectedAsync")!;
        Check(Displayed() == first && View() == "ImageView", "Explicit nested preview in the hidden host");
        RenderLayout("nested", "OpenFileButton", "BrowseButton", "RevealInFolderButton");
        await (Task)Invoke("ReturnToFolderAsync")!;
        Check(Displayed() == fixtures && contents.SelectedItem is { } selected &&
            (string?)selected.GetType().GetProperty("Name")!.GetValue(selected) == "a.png", "Folder return selects the original row");
        await Prepare(first, second);
        Check(View() == "ImageView" && Element<Image>("SecondPicture").Source is BitmapSource,
            "Two ordinary photos load into a single comparison");
        RenderLayout("comparison", "SearchFileButton", "RefreshFileButton", "PinFileButton", "RepresentationBar", "ClosePreviewButton");
        Invoke("SetComparisonZoom", 2d);
        Field("_comparisonOffset").SetValue(window, new Vector(15, 23));
        Invoke("SetComparisonMode", 1);
        Invoke("SetComparisonMode", 2);
        Check(Displayed() == second && (double)Field("_imageZoom").GetValue(window)! == 2 &&
            (Vector)Field("_comparisonOffset").GetValue(window)! == new Vector(15, 23), "B keeps the camera and becomes the action target");
        Invoke("CopyPreview", false);
        Check(ReferenceEquals(copiedImage, Element<Image>("SecondPicture").Source), "Copy uses displayed B in the decoded resolution");
        Invoke("SetComparisonMode", 0);
        Check(Displayed() == first && Element<Image>("FirstPicture").Width == Element<Image>("SecondPicture").Width,
            "Side-by-side shares scale with A as primary");

        var hiddenSize = new Size(window.Width, window.Height);
        await Prepare(first);
        Check(hiddenSize == new Size(window.Width, window.Height) &&
            Field("_preparedBounds").GetValue(window) is Rect { Width: >= 520, Height: >= 340 },
            "Queue the final photo size without allocating intermediate hidden window surfaces");
        Check(Element<Image>("SecondPicture").Source is null, "Leaving comparison releases B");
        Invoke("HandleToolShortcut", Key.P, ModifierKeys.Control, null, false);
        Invoke("HandleToolShortcut", Key.P, ModifierKeys.Control, null, true);
        Invoke("UpdatePreviewFromExplorer", second);
        Check(window.Preview.RequestedPath == first, "A pinned preview ignores selection changes");
        Invoke("TogglePin");
        var oldBitmap = Element<Image>("PreviewImage").Source;
        Invoke("SetImageZoom", 2d, null);
        WriteImage(first, Colors.Olive);
        await (Task)Invoke("RefreshFileAsync")!;
        Check((double)Field("_imageZoom").GetValue(window)! == 2 &&
            Element<Image>("PreviewImage").Source is BitmapSource fresh && !ReferenceEquals(fresh, oldBitmap),
            "F5 invalidates the cache and restores zoom");
        var requests = new List<ProcessStartInfo>();
        Field("_launch").SetValue(window, new Func<ProcessStartInfo, Process?>(command =>
        {
            requests.Add(command);
            return null;
        }));
        window.Preview.Begin(second, hidden: true, activateWindow: false, confirmExplorer: true);
        Invoke("OpenCurrent");
        Check(requests.Count == 1 && requests[0].FileName == first, "Open uses the displayed A while B is pending");
        await Prepare(first);
        window.Preview.Begin(second, hidden: true, activateWindow: false, confirmExplorer: true);
        Invoke("RevealCurrent");
        Check(requests.Count == 2 && requests[1].Arguments.Contains(first), "Reveal targets displayed A");
        await Prepare(first);
        var blocked = (SemaphoreSlim)typeof(MainWindow).Assembly.GetType("QuickPreview.IsolatedPreviewWorker")!
            .GetProperty("WorkerGate", Flags)!.GetValue(null)!;
        await blocked.WaitAsync();
        Task b, c;
        try
        {
            b = Prepare(second);
            c = Prepare(last);
        }
        finally { blocked.Release(); }
        await Task.WhenAll(b, c);
        Check(Displayed() == last && Element<TextBlock>("FileNameText").Text == "c.png" && View() == "ImageView",
            "Late completion of B cannot overwrite C");
        var source = PresentationSource.FromVisual(window)!;
        foreach (var control in new[] { "ClosePreviewButton", "RevealInFolderButton", "OpenFileButton", "PinFileButton" })
        {
            var button = Element<Button>(control);
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, Key.Enter)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = button };
            button.RaiseEvent(key);
            Check(!key.Handled && requests.Count == 2, $"Enter routed to {control} without invoking Open");
        }
        Element<Button>("RevealInFolderButton").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(requests.Count == 3 && requests[2].FileName == "explorer.exe" && requests[2].Arguments.Contains(last),
            "Reveal button dispatches exactly its own command");
        var rect = (Rect)Invoke("LogicalArea", new System.Drawing.Rectangle(-2400, -900, 2400, 1800), new DpiScale(1.5, 1.5))!;
        Check(rect == new Rect(-1600, -600, 1600, 1200), "Per-monitor conversion preserves negative coordinates");
        await Prepare(first);
        var tiny = (BitmapSource)Element<Image>("PreviewImage").Source;
        Check(window.Preview.Confirm(first), "Confirm only the prepared image before measuring its fit");
        Field("_preparedBounds").SetValue(window, null);
        Invoke("ResetWindowSizingSession");
        Invoke("FitWindowToImage", tiny);
        var small = new Size(window.Width, window.Height);
        var area = (Rect)Invoke("PreviewWorkArea", new object?[] { null })!;
        Invoke("ShowOnly", Element<FrameworkElement>("LoadingView"));
        Check(new Size(window.Width, window.Height) == small, "Transient loading does not resize the window");
        Invoke("ShowOnly", Element<FrameworkElement>("TextView"));
        var ordinary = new Size(window.Width, window.Height);
        Check(ordinary.Width >= Math.Min(1000, area.Width * 0.86) - 1 &&
            ordinary.Height >= Math.Min(700, area.Height * 0.86) - 1, "Tiny image to text restores reading size");
        Invoke("FitWindowToImage", tiny);
        Invoke("ShowOnly", Element<FrameworkElement>("ArchiveView"));
        Check(new Size(window.Width, window.Height) == ordinary, "Tiny image to archive restores reading size");
        window.Width = Math.Max(window.MinWidth, ordinary.Width - 55);
        window.Height = Math.Max(window.MinHeight, ordinary.Height - 30);
        var manual = new Size(window.Width, window.Height);
        Invoke("FitWindowToImage", tiny);
        Invoke("ShowOnly", Element<FrameworkElement>("TextView"));
        Check(new Size(window.Width, window.Height) == manual, "Manual reading size survives tiny photo");
        var negative = (Rect)Invoke("PreviewFrameBounds", new Rect(-1800, -900, 1800, 900),
            new Point(-100, -60), new Size(1000, 700), new Size(520, 340))!;
        Check(negative == new Rect(-1000, -700, 1000, 700), "Restored bounds stay on the selected monitor");
        await BrowserFailuresAsync();
        if (Environment.GetCommandLineArgs().Contains("--browser")) await CheckHiddenBrowserAsync(fixtures);
        if (Environment.GetCommandLineArgs().Contains("--webm")) await CheckWebmAsync(fixtures);
        CheckSeekAndPause(fixtures);
        CheckAccentButtons();
        await Prepare(text);
        var firstFile = Element<TextBox>("PreviewText");
        File.WriteAllText(text, "Revised log");
        await (Task)Invoke("RefreshFileAsync")!;
        Check(firstFile.Text == "Revised log", "F5 reopens a saved text file");
        await Prepare(csv);
        if (Field("_sourceProbeTask").GetValue(window) is Task probe) await probe;
        Element<TabControl>("PreviewTabs").SelectedIndex = 1;
        if (Field("_sourceLoadTask").GetValue(window) is Task task) await task;
        Invoke("OpenPreviewSearch");
        input.Text = "Steel";
        Invoke("RefreshPreviewSearch");
        Check(Element<TextBox>("SourcePreviewText").SelectedText == "Steel", "Source tab searches raw text");
        Invoke("ClosePreviewSearch");
        window.HidePreview();
        Check(document.Text.Length == 0 && Element<Image>("PreviewImage").Source is null &&
            Element<Border>("AudioArtworkBorder").Background is not ImageBrush && Displayed() is null, "Hide releases document and image references");
#if DEBUG
        var series = new List<(string Stage, int Rounds)> { ("warm-before", 2), ("warm-after", 12) };
        if (Environment.GetCommandLineArgs().Contains("--soak"))
            series.AddRange(new[] { ("warm-108", 24), ("warm-216", 36), ("warm-324", 36), ("warm-settled", 0) });
        foreach (var (stage, rounds) in series)
        {
            for (var i = 0; i < rounds; i++)
            {
                await Prepare(first);
                await Prepare(last);
                await Prepare(text);
            }
            window.HidePreview();
            await Task.Delay(rounds == 0 ? 5000 : 500);
            // Normalize deferred WPF resource release in the test process only.
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            await Task.Delay(300);
            Invoke("RecordResourceSample", stage);
            var log = Path.Combine(AppContext.BaseDirectory, "preview-resources.jsonl");
            string? sample = null;
            for (var attempt = 0; attempt < 40 && sample is null; attempt++)
            {
                await Task.Delay(50);
                if (!File.Exists(log)) continue;
                using var inputLog = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(inputLog);
                while (reader.ReadLine() is { } line)
                    if (line.EndsWith('}') && line.Contains($"\"Stage\":\"{stage}\"") &&
                        line.Contains($"\"OwnerPid\":{Environment.ProcessId},")) sample = line;
            }
            Check(sample is not null && !sample.Contains(fixtures) && !sample.Contains("a.png"),
                "Resource sample belongs to the test process and contains no file name");
            Check(!window.IsVisible && Displayed() is null, "Warm resource sample after hiding");
        }
#endif
    }

    private static async Task CheckHiddenBrowserAsync(string fixtures)
    {
        var pdf = Path.Combine(AppContext.BaseDirectory, "preview.pdf");
        await Prepare(pdf);
        Check(View() == "PdfView", "WebView PDF opens after simulated failure: " + View() + " " + Element<TextBlock>("ErrorText").Text);
        var model = Path.Combine(fixtures, "example.obj");
        File.WriteAllText(model, "v 0 0 0\nv 10 0 0\nv 0 10 0\nf 1 2 3\n");
        await Prepare(model);
        Check(View() == "ModelView", "Hidden WebView loads OBJ: " + View() + " " + Element<TextBlock>("ErrorText").Text);
        var browser = Element<Microsoft.Web.WebView2.Wpf.WebView2CompositionControl>("ModelWebView");
        Check((bool)Invoke("BrowserWorkNeeded", Invoke("BrowserFor", browser))!, "Hidden model stays awake while awaiting Explorer confirmation");
        Check(browser.CoreWebView2.Profile.IsInPrivateModeEnabled, "3D preview uses an ephemeral profile");
        Check(string.Equals(Path.TrimEndingDirectorySeparator(browser.CoreWebView2.Environment.UserDataFolder),
            Path.Combine(Output, "BrowserProfile"), StringComparison.OrdinalIgnoreCase), "Isolated WebView2 profile");
        var orientation = typeof(MainWindow).Assembly.GetType("QuickPreview.ModelPreviewService")!
            .GetMethod("UsesExplorer3DOrientation", Flags)!;
        bool UsesProvider(string path) => (bool)orientation.Invoke(null, new object[] { path })!;
        var ortho = await browser.CoreWebView2.ExecuteScriptAsync("!!window.quickPreviewModel.viewer.GetViewer().camera.isOrthographicCamera");
        Check(ortho == (UsesProvider(model) ? "true" : "false") && !UsesProvider("other.glb"),
            "Camera follows the installed Explorer thumbnail provider");
        var before = await browser.CoreWebView2.ExecuteScriptAsync("(()=>{const q=window.quickPreviewModel;document.getElementById('viewport').dispatchEvent(new Event('pointerdown')); const c=q.viewer.GetViewer().GetCamera().Clone(); c.eye.x+=2; q.viewer.GetViewer().SetCamera(c);return q.captureCamera();})()");
        Check(before.Length > 10, "Manually moved model camera is serializable");
        await (Task)Invoke("RefreshFileAsync")!;
        var after = await browser.CoreWebView2.ExecuteScriptAsync("window.quickPreviewModel.captureCamera()");
        Check(before == after, $"F5 restores model camera. Before {before} after {after}");
        // On build machines without the handler, simulate just the manifest
        // flag. On the target PC test the real registration end-to-end.
        string? fixtureOverride = null;
        if (!new[] { "unit.STL", "unit.obj", "unit.3mf", "a.ply", "a.amf", "a.off", "a.step", "a.stp" }.All(UsesProvider))
            fixtureOverride = await browser.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(@"
                const originalFetch = window.fetch;
                window.fetch = async (...args) => {
                    const response = await originalFetch(...args);
                    if (!String(args[0]).startsWith('config.json?')) return response;
                    return Response.json({ ...await response.json(), explorer3DOrientation: true });
                };");
        try
        {
            await StlOrientation.CheckAsync(fixtures, browser.CoreWebView2, path => Prepare(path), () =>
            {
                return (Task)Invoke("RefreshFileAsync")!;
            }, Check);
        }
        finally
        {
            if (fixtureOverride is not null) browser.CoreWebView2.RemoveScriptToExecuteOnDocumentCreated(fixtureOverride);
        }
        await StlImportChecks.CheckAsync(fixtures, browser.CoreWebView2, path => Prepare(path), Check);
        await Prepare(pdf);
        Check(View() == "PdfView" && !window.IsVisible, "Reuse PDF after 3D without showing a window");
        var book = Path.Combine(fixtures, "report.xlsx");
        using (var package = ZipFile.Open(book, ZipArchiveMode.Create))
        {
            void Part(string name, string body)
            {
                using var output = new StreamWriter(package.CreateEntry(name).Open());
                output.Write(body);
            }
            const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            const string pkg = "http://schemas.openxmlformats.org/package/2006/relationships";
            Part("[Content_Types].xml", "<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/></Types>");
            Part("_rels/.rels", $"<Relationships xmlns='{pkg}'><Relationship Id='main' Target='xl/workbook.xml' Type='{rel}/officeDocument'/></Relationships>");
            Part("xl/workbook.xml", $"<workbook xmlns='{ns}' xmlns:r='{rel}'><sheets><sheet name='Report' sheetId='1' r:id='one'/></sheets></workbook>");
            Part("xl/_rels/workbook.xml.rels", $"<Relationships xmlns='{pkg}'><Relationship Id='one' Target='worksheets/sheet1.xml' Type='{rel}/worksheet'/></Relationships>");
            Part("xl/worksheets/sheet1.xml", $"<worksheet xmlns='{ns}'><sheetData><row r='1'><c r='A1'><v>42</v></c></row></sheetData></worksheet>");
        }
        await Prepare(book);
        Check(View() == "SpreadsheetView" && Displayed() == book,
            "Workbook loads in the third hidden WebView: " + View() + " " + Element<TextBlock>("ErrorText").Text);

        var zip = Path.Combine(fixtures, "test.zip");
        var stl = StlOrientation.StlPath(fixtures);
        foreach (var (a, b, target, panel) in new[]
        {
            (model, pdf, zip, "ArchiveView"), (zip, model, pdf, "PdfView"), (pdf, zip, model, "ModelView"),
            (pdf, zip, stl, "ModelView"), (stl, model, stl, "ModelView")
        })
        {
            var first = Prepare(a);
            await Task.Delay(18);
            var middle = Prepare(b);
            await Task.Delay(12);
            await Task.WhenAll(first, middle, Prepare(target));
            await Dispatcher.Yield(DispatcherPriority.Background);
            Check(!window.IsVisible && View() == panel && Displayed() == target &&
                Element<TextBlock>("FileNameText").Text == Path.GetFileName(target),
                $"Superseded mixed requests must leave {panel} and its correct file, got {View()}");
        }
        Invoke("ReleaseIdleResources");
        Check(ReferenceEquals(browser, window.FindName("ModelWebView")), "Do not unload an active preview");
        using var renderer = Process.GetProcessById((int)browser.CoreWebView2.BrowserProcessId);
        var cacheTimer = (DispatcherTimer)Field("_cacheIdleTimer").GetValue(window)!;
        var browserTimer = (DispatcherTimer)Field("_browserIdleTimer").GetValue(window)!;
        Check(cacheTimer.Interval == TimeSpan.FromSeconds(30) && browserTimer.Interval == TimeSpan.FromMinutes(5),
            "Separate cache and browser lifetimes");
        window.HidePreview();
        Check(cacheTimer.IsEnabled && browserTimer.IsEnabled, "Hiding schedules both cleanup stages");
        Check(Field("_modelSession").GetValue(window) is null && Displayed() is null, "Closing releases the STL session");
        for (int i = 0; i < 80 && !(bool)Invoke("CanRetainBrowser")!; i++) await Task.Delay(50);
        Check((bool)Invoke("CanRetainBrowser")!, "Only an empty, suspended model viewer can stay warm");
        if (Environment.GetCommandLineArgs().Contains("--browser-idle"))
        {
            await Task.Delay(TimeSpan.FromSeconds(33));
            Check(!cacheTimer.IsEnabled, "Real 30-second trim fired");
        }
        else Invoke("TrimIdleResources");
        Check(!renderer.HasExited && browser.CoreWebView2.IsSuspended && browser.CoreWebView2.Source == "about:blank" &&
            browserTimer.IsEnabled && ReferenceEquals(browser, window.FindName("ModelWebView")), "Blank model viewer survives cache trim");
        Check(Element<FrameworkElement>("PdfWebView").Parent is null && Element<FrameworkElement>("SpreadsheetWebView").Parent is null,
            "Cache trim releases other browser controllers");
        var watch = Stopwatch.StartNew();
        await Prepare(stl);
        Console.WriteLine($"Warm STL after cache trim: {watch.ElapsedMilliseconds} ms");
        Check(!cacheTimer.IsEnabled && !browserTimer.IsEnabled && !browser.CoreWebView2.IsSuspended &&
            browser.CoreWebView2.BrowserProcessId == renderer.Id && View() == "ModelView" && Displayed() == stl,
            "STL reuses the suspended browser and cancels both timers");
        Invoke("TrimIdleResources");
        Invoke("ReleaseIdleResources");
        Check(ReferenceEquals(browser, window.FindName("ModelWebView")), "Stale timer cannot release an active viewer");
        // Exercise the real dispatcher callback without keeping the test open for five minutes.
        browserTimer.Interval = TimeSpan.FromMilliseconds(250);
        window.HidePreview();
        for (int i = 0; i < 100 && !renderer.HasExited; i++) await Task.Delay(75);
        Check(renderer.HasExited && !cacheTimer.IsEnabled && !browserTimer.IsEnabled, "Long idle releases WebView2");
        Check(!ReferenceEquals(browser, window.FindName("ModelWebView")) && Field("_webEnvironmentTask").GetValue(window) is null,
            "Idle releases WebView controllers");
        foreach (var name in new[] { "ModelWebView", "PdfWebView", "SpreadsheetWebView", "VideoWebView" })
        {
            var control = Element<FrameworkElement>(name);
            var host = Invoke("BrowserFor", control)!;
            Check(control.Parent is null && host.GetType().GetField("_initialization", Flags)!.GetValue(host) is null,
                name + " stays detached until needed");
        }
        foreach (var (file, panel) in new[] { (stl, "ModelView"), (book, "SpreadsheetView"), (pdf, "PdfView") })
        {
            await Prepare(file);
            Check(View() == panel && Displayed() == file,
                $"{panel} restarts after idle release: " + View() + " " + Element<TextBlock>("ErrorText").Text);
            browserTimer.Interval = TimeSpan.FromMinutes(5);
            var expected = Element<Microsoft.Web.WebView2.Wpf.WebView2CompositionControl>(
                file == stl ? "ModelWebView" : file == book ? "SpreadsheetWebView" : "PdfWebView");
            window.HidePreview();
            for (int i = 0; i < 80 && !(bool)Invoke("CanRetainBrowser")!; i++) await Task.Delay(50);
            Invoke("TrimIdleResources");
            Check(expected.Parent is not null && expected.CoreWebView2.IsSuspended &&
                expected.CoreWebView2.Source == "about:blank", panel + " stays blank and suspended");
            await Prepare(file);
            Check(View() == panel && Displayed() == file && expected.Parent is not null &&
                !expected.CoreWebView2.IsSuspended, panel + " resumes from suspension");
            if (file == pdf)
            {
                await Prepare(zip);
                window.HidePreview();
                Check(!browserTimer.IsEnabled, "An archive does not extend the browser lifetime");
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Invoke("TrimIdleResources");
            }
            else
            {
                window.HidePreview();
                for (int i = 0; i < 80 && !(bool)Invoke("CanRetainBrowser")!; i++) await Task.Delay(50);
                Check((bool)Invoke("CanRetainBrowser")!, panel + " suspended before forced cleanup");
                Invoke("ReleaseIdleResources");
            }
            Check(Field("_webEnvironmentTask").GetValue(window) is null, "Next format starts its own environment");
        }
    }

    private static void CheckAccentButtons()
    {
        foreach (var name in new[] { "AudioPlayPauseButton", "VideoPlayPauseButton", "OpenFileButton" })
        {
            var button = Element<Button>(name);
            button.ApplyTemplate();
            var chrome = (Border)button.Template.FindName("Chrome", button);
            var media = name != "OpenFileButton";
            Check(chrome.CornerRadius == new CornerRadius(media ? 24 : 8) &&
                chrome.Background == Application.Current.Resources["AccentBrush"] &&
                button.Foreground == Application.Current.Resources["AccentTextBrush"] &&
                (!media || button.Width == 48 && button.Height == 48), name + " keeps its accent and shape");
        }
        var contrast = typeof(App).Assembly.GetType("QuickPreview.ThemeService")!
            .GetMethod("GetContrastingTextColor", Flags)!;
        Color Text(Color background) => (Color)contrast.Invoke(null, new object[] { background })!;
        Check(Text(Colors.DarkBlue) == Colors.White && Text(Colors.Gold) == Colors.Black &&
            Text(Color.FromRgb(255, 0, 0)) == Colors.Black, "Contrasting labels for dark, light and red accents");
    }

    private static void CheckSeekAndPause(string fixtures)
    {
        // Use the real WPF controls and silent PCM. No foreground window, keyboard
        // hook or synthetic timer state is needed to exercise pause and end.
        var sound = Path.Combine(fixtures, "silence.wav");
        using (var file = new BinaryWriter(File.Create(sound)))
        {
            const int samples = 8000 * 75;
            file.Write("RIFF".ToCharArray());
            file.Write(36 + samples);
            file.Write("WAVEfmt ".ToCharArray());
            file.Write(16); file.Write((short)1); file.Write((short)1);
            file.Write(8000); file.Write(8000); file.Write((short)1); file.Write((short)8);
            file.Write("data".ToCharArray());
            file.Write(samples);
            var pcm = new byte[samples];
            Array.Fill(pcm, (byte)128);
            file.Write(pcm);
        }

        var media = (MediaController)Field("_media").GetValue(window)!;
        var slider = Element<Slider>("AudioPositionSlider");
        var play = Element<Button>("AudioPlayPauseButton");
        media.PrepareAudio(sound);
        Check(media.IsPending && !media.IsPlaying, "Audio waits for presentation");
        slider.Maximum = 75;
        slider.Value = 72;
        Check(Element<TextBlock>("AudioTimeText").Text == "1:12", "Seek updates time even without mouse input");
        media.StartPending();
        Check(media.IsPlaying, "Starting audio enables position updates");
        play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(!media.IsPlaying, "Pause stops the 250ms timer");
        media.Stop();
        media.PrepareVideo(sound);
        media.StartPending();
        Element<MediaElement>("VideoMedia").RaiseEvent(new RoutedEventArgs(MediaElement.MediaEndedEvent));
        Check(!media.IsPlaying, "End of media stops the timer");
        media.Stop();
        media.StartPending();
        Check(!media.IsActive && !media.IsPlaying, "Confirmation cannot restart a stopped session");
    }

    private static async Task BrowserFailuresAsync()
    {
        var old = Element<FrameworkElement>("PdfWebView");
        var host = Invoke("BrowserFor", old)!;
        var initialization = host.GetType().GetField("_initialization", Flags)!;
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        async Task<TaskCompletionSource> CancelStartAsync(FrameworkElement browser)
        {
            var pending = new TaskCompletionSource();
            initialization.SetValue(host, pending.Task);
            try { await (Task)Invoke("EnsureBrowserAsync", browser, cancel.Token)!; }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Check(ReferenceEquals(initialization.GetValue(host), pending.Task), "Canceling a file preserves pending browser initialization");
            return pending;
        }

        var stale = await CancelStartAsync(old);
        host.GetType().GetMethod("Reset", Flags)!.Invoke(host, null);
        var current = Element<FrameworkElement>("PdfWebView");
        var active = await CancelStartAsync(current);
        stale.SetException(new InvalidOperationException("Superseded startup failed"));
        await Dispatcher.Yield(DispatcherPriority.Background);
        Check(old != current && current == Element<FrameworkElement>("PdfWebView") &&
            ReferenceEquals(initialization.GetValue(host), active.Task), "A late failure cannot reset the next controller");
        active.SetException(new InvalidOperationException("Simulated failure"));
        await Dispatcher.Yield(DispatcherPriority.Background);
        Check(initialization.GetValue(host) is null && current != Element<FrameworkElement>("PdfWebView"),
            "A failed browser is replaced before the next request");
    }

    private static string? Displayed() => window.Preview.Displayed?.Path;

    private static string? View() => (Field("_visualPreviewView").GetValue(window) as FrameworkElement)?.Name;

    private static void CheckFooter(Border surface, bool browsing)
    {
        static Rect Bounds(FrameworkElement element, Visual parent) =>
            element.TransformToAncestor(parent).TransformBounds(new Rect(element.RenderSize));
        var open = Element<Button>("OpenFileButton");
        var reveal = Element<Button>("RevealInFolderButton");
        var browse = Element<Button>("BrowseButton");
        var hint = Element<TextBlock>("ShortcutHint");
        Check((browse.Visibility == Visibility.Visible) == browsing &&
            (hint.Visibility == Visibility.Visible) != browsing, "Folder action replaces only the shortcut hint");
        var left = Bounds(open, surface);
        var right = Bounds(reveal, surface);
        var middle = Bounds(browsing ? browse : hint, surface);
        Check(Math.Abs(middle.Top + middle.Height / 2 - left.Top - left.Height / 2) <= 1,
            "Middle action or shortcut stays centered vertically");
        Check(Math.Abs(left.Top - right.Top) <= 1 && Math.Abs(left.Height - right.Height) <= 1 && Math.Abs(left.Height - 32) <= 1 &&
            left.Right + 6 <= middle.Left && middle.Right + 6 <= right.Left &&
            Math.Abs(middle.Left + middle.Width / 2 - surface.ActualWidth / 2) <= 1, "Footer alignment and spacing");
        foreach (var button in browsing ? new[] { open, browse, reveal } : new[] { open, reveal })
        {
            var chrome = (Border)button.Template.FindName("Chrome", button);
            var label = (ContentPresenter)chrome.Child;
            var text = Bounds(label, button);
            Check(chrome.Background is SolidColorBrush { Color.A: 255 } &&
                chrome.Background == Application.Current.Resources[button == open ? "AccentBrush" : "ControlFillBrush"] &&
                (button == open || chrome.BorderBrush == Application.Current.Resources["ControlStrokeBrush"]),
                "Visible footer action " + button.Name);
            Check(text.Left >= 6 && text.Right <= button.ActualWidth - 6 && text.Height <= button.ActualHeight &&
                Math.Abs(text.Left + text.Width / 2 - button.ActualWidth / 2) <= 1 &&
                Math.Abs(text.Top + text.Height / 2 - button.ActualHeight / 2) <= 1, "Centered footer label " + button.Name);
        }
    }

    private static void RenderLayout(string label, params string[] controls)
    {
        var type = typeof(App).Assembly.GetType("QuickPreview.ThemeService")!;
        using var theme = (IDisposable)Activator.CreateInstance(type, nonPublic: true)!;
        var surface = Element<Border>("WindowSurface");
        foreach (var palette in new[] { "light", "dark" })
        foreach (var width in new[] { 520, 1040 })
        foreach (var scale in new[] { 1d, 1.25 })
        {
            Environment.SetEnvironmentVariable("QUICKPREVIEW_TEST_THEME", palette);
            type.GetMethod("ApplyTheme", Flags)!.Invoke(theme, null);
            var targets = new[] { "SearchBox", "FileNameText", "FileMetaText", "OpenFileButton", "RevealInFolderButton", "BrowseButton", "ShortcutHint", "SearchCount" };
            if (label == "webm") targets = targets.Append("VideoTimeText").ToArray();
            var originals = targets.Select(name => Element<FrameworkElement>(name)).Select(control =>
                (Control: control, Original: (double)control.GetValue(Control.FontSizeProperty))).ToList();
            foreach (var (element, size) in originals) element.SetCurrentValue(Control.FontSizeProperty, size * scale);
            var area = new Size(width, 420);
            window.Width = width;
            window.Height = area.Height;
            window.UpdateLayout();
            surface.Measure(area);
            surface.Arrange(new Rect(area));
            if (label == "timing")
            {
                var overlay = Element<Border>("DebugTimingBadge");
                var timingText = Element<TextBlock>("DebugTimingText");
                var rect = overlay.TransformToAncestor(surface).TransformBounds(new Rect(overlay.RenderSize));
                Check(rect.Left >= 0 && rect.Right <= width + 1 && rect.Bottom <= area.Height - 54 &&
                    timingText.ActualHeight >= timingText.DesiredSize.Height - 1, "Debug metrics fit the content area");
            }
            if (label == "comparison")
            {
                Invoke("FitComparison");
                surface.Measure(area);
                surface.Arrange(new Rect(area));
                foreach (var name in new[] { "FirstPicture", "SecondPicture" })
                {
                    var picture = Element<Image>(name);
                    var canvas = (Canvas)picture.Parent;
                    canvas.InvalidateMeasure();
                    canvas.Measure(canvas.RenderSize);
                    canvas.Arrange(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(canvas));
                    var actual = picture.TransformToAncestor(canvas).TransformBounds(new Rect(picture.RenderSize));
                    Check(Math.Abs(actual.Left + actual.Width / 2 - canvas.ActualWidth / 2) <= 1 &&
                        Math.Abs(actual.Top + actual.Height / 2 - canvas.ActualHeight / 2) <= 1 &&
                        actual.Width > 0 && actual.Width <= canvas.ActualWidth + 1 && actual.Height <= canvas.ActualHeight + 1,
                        $"Centered and fully fitted {name} {width} {scale}");
                }
            }
            CheckFooter(surface, label is "folder" or "nested");
            var bounds = controls.Select(name => Element<FrameworkElement>(name))
                .Select(control => control.TransformToAncestor(surface).TransformBounds(new Rect(control.RenderSize))).ToArray();
            Check(bounds.All(b => b.Width > 0 && b.Left >= 0 && b.Right <= width + 1 &&
                (label == "webm"
                    ? Math.Abs(b.Top + b.Height / 2 - bounds[0].Top - bounds[0].Height / 2) <= 1
                    : Math.Abs(b.Top - bounds[0].Top) <= 1 && Math.Abs(b.Bottom - bounds[0].Bottom) <= 1)),
                $"Control alignment {label} {width} {scale} {palette}: {string.Join(", ", bounds)}");
            Check(bounds.Zip(bounds.Skip(1)).All(pair => pair.First.Right <= pair.Second.Left + 1), "No overlapping controls");
            if (label == "webm")
            {
                var video = Element<Grid>("VideoSurface");
                var bottom = video.TransformToAncestor(surface).Transform(new Point(0, video.ActualHeight)).Y;
                Check(video.ClipToBounds && bounds.All(b => b.Top >= bottom), "Video stays above playback controls");
            }
            var bitmap = new RenderTargetBitmap(width, 420, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(surface);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(Output, $"{label}-{palette}-{width}-{(int)(100 * scale)}.png"));
            encoder.Save(output);
            foreach (var (element, size) in originals) element.SetCurrentValue(Control.FontSizeProperty, size);
        }
    }

    private static void WriteImage(string path, Color color)
    {
        var pixels = new byte[260 * 180 * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = color.B; pixels[index + 1] = color.G; pixels[index + 2] = color.R; pixels[index + 3] = 255;
        }
        var bitmap = BitmapSource.Create(260, 180, 96, 96, PixelFormats.Bgra32, null, pixels, 260 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        encoder.Save(output);
    }
}
