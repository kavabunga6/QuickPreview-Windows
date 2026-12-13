using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QuickPreview;

internal static class Program
{
    private static readonly Type Hook = typeof(App).Assembly.GetType("QuickPreview.GlobalKeyboardHook", true)!;
    private static readonly List<object> Measurements = new();
    private static readonly List<object> RowMeasurements = new();
    private static readonly List<string> Failures = new();
    private static int _exit, _checks;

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
        var folder = Path.Combine(fixtures, "Original read-only folder");
        var empty = Path.Combine(fixtures, "Original empty folder");
        Directory.CreateDirectory(output); Directory.CreateDirectory(folder); Directory.CreateDirectory(empty);
        for (var index = 0; index < 70; index++) File.WriteAllText(Path.Combine(folder, $"File {index:000}.txt"), "Original folder fixture " + index);
        foreach (var name in new[] { "Folder A", "Folder B", "Folder C" }) Directory.CreateDirectory(Path.Combine(folder, name));
        var command = Path.Combine(folder, "Do not run.cmd");
        File.WriteAllText(command, "rem Local command preview fixture\r\n");
        var shortcut = Path.Combine(folder, "Shortcut.lnk");
        File.WriteAllText(shortcut, "Fixture with a blocked extension");
        var commandHash = Hash(command);
        File.WriteAllText(Path.Combine(folder, "zzzz Last original row with a deliberately long filename.txt"), "Last row must remain reachable by scrolling.");
        var expectedNames = Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
        var png = Path.Combine(fixtures, "original.png"); WritePng(png);
        var svg = Path.Combine(fixtures, "original-source.svg");
        File.WriteAllText(svg, "<svg xmlns='http://www.w3.org/2000/svg' width='320' height='180'><rect width='320' height='180' rx='16' fill='#527fa9'/><circle cx='220' cy='80' r='45' fill='#e9cf89'/></svg>");

        var window = new MainWindow(); app.MainWindow = window;
        var launches = 0;
        typeof(MainWindow).GetField("_launch", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(window, new Func<ProcessStartInfo, Process?>(_ => { launches++; return null; }));
        var themeType = typeof(App).Assembly.GetType("QuickPreview.ThemeService", true)!;
        using var theme = (IDisposable)Activator.CreateInstance(themeType, nonPublic: true)!;
        themeType.GetMethod("RegisterWindow")!.Invoke(theme, new object[] { window });
        try
        {
            await ShowAsync(window, folder);
            var list = Control<ListView>(window, "FolderEntriesList");
            Check(Control<FrameworkElement>(window, "FolderView").IsVisible && list.IsVisible, "Folder opens as a real native list view");
            Check(list.Items.Count == expectedNames.Length && list.Items.Count > 24, "All own folder entries beyond the previous 24-row limit are present");
            var actualNames = list.Items.Cast<object>().Select(item => Value(item, "Name")).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
            Check(actualNames.SequenceEqual(expectedNames), "Folder rows preserve the complete original entry names");
            Check(list.Items.Cast<object>().All(item =>
                item.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)
                    .All(property => property.Name is "Name" or "Kind" or "Size" or "IsDirectory") &&
                new[] { "Name", "Kind", "Size" }.All(name => item.GetType().GetProperty(name)?.GetValue(item) is string) &&
                item.GetType().GetProperty("IsDirectory")?.GetValue(item) is bool isDirectory &&
                isDirectory == Directory.Exists(Path.Combine(folder, Value(item, "Name")))),
                "Folder rows expose only labels and the directory flag, with no executable paths or commands");
            Check(VirtualizingPanel.GetIsVirtualizing(list) && ScrollViewer.GetCanContentScroll(list), "Folder list retains virtualization and content scrolling");
            Check(Control<Border>(window, "RepresentationBar").IsVisible && !Control<Border>(window, "RepresentationBar").IsEnabled,
                "Folder keeps its unavailable representation switcher visible and disabled");

            foreach (var themeName in new[] { "light", "dark" })
            {
                Environment.SetEnvironmentVariable("QUICKPREVIEW_TEST_THEME", themeName);
                themeType.GetMethod("ApplyTheme", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(theme, null);
                foreach (var width in new[] { 520d, 1040d })
                foreach (var scale in new[] { 1d, 1.25d })
                {
                    window.Width = width; window.Height = 500;
                    await SettleAsync(window);
                    using (ScaleText(window, scale))
                    {
                        await SettleAsync(window);
                        var scenario = $"folder-{themeName}-{width:0}-{scale * 100:0}";
                        var scroll = Descendants<ScrollViewer>(list).First();
                        scroll.ScrollToHome(); await SettleAsync(window);
                        var realizedAtTop = list.Items.Cast<object>().Count(item => list.ItemContainerGenerator.ContainerFromItem(item) is not null);
                        Check(scroll.ScrollableHeight > 0 && realizedAtTop < list.Items.Count, scenario + ": folder rows are scrollable and virtualized");
                        Capture(window, Path.Combine(output, scenario + "-top.png"));
                        var vertical = Descendants<ScrollBar>(list).First(bar => bar.IsVisible && bar.Orientation == Orientation.Vertical);
                        var beforePage = scroll.VerticalOffset;
                        Check(ScrollBar.PageDownCommand.CanExecute(null, vertical), scenario + ": real vertical track accepts its PageDown command");
                        ScrollBar.PageDownCommand.Execute(null, vertical);
                        await SettleAsync(window);
                        var afterPage = scroll.VerticalOffset;
                        Check(afterPage > beforePage, scenario + ": themed native scroll track advances the actual list viewport");
                        var last = list.Items[list.Items.Count - 1];
                        list.ScrollIntoView(last); await SettleAsync(window);
                        var lastRow = (ListViewItem?)list.ItemContainerGenerator.ContainerFromItem(last);
                        Check(lastRow is { IsVisible: true } && scroll.VerticalOffset > 0, scenario + ": scrolling reaches the last original row");
                        if (lastRow is not null)
                        {
                            var bounds = Bounds(lastRow, list);
                            Check(bounds.Top >= -1 && bounds.Bottom <= list.ActualHeight + 1, scenario + ": last row fits inside the list viewport");
                            MeasureRow(lastRow, last, list, scenario);
                        }
                        var close = Bounds(Control<Button>(window, "ClosePreviewButton"), window);
                        var header = Bounds(Control<Border>(window, "HeaderChrome"), window);
                        Check(Math.Abs(close.Top + close.Height / 2 - header.Top - header.Height / 2) <= 1,
                            scenario + ": close control stays aligned with the disabled switcher");
                        Capture(window, Path.Combine(output, scenario + "-bottom.png"));
                        Measurements.Add(new { Scenario = scenario, Items = list.Items.Count, RealizedAtTop = realizedAtTop,
                            ScrollableHeight = scroll.ScrollableHeight, LastOffset = scroll.VerticalOffset,
                            PageDownBefore = beforePage, PageDownAfter = afterPage,
                            LastName = Value(last, "Name"), Width = window.ActualWidth, TextScale = scale });
                    }
                }
            }

            async Task<ListViewItem> SelectRowAsync(string path)
            {
                var row = list.Items.Cast<object>().Single(item => Value(item, "Name") == Path.GetFileName(path));
                list.SelectedItem = row;
                list.ScrollIntoView(row);
                await SettleAsync(window);
                return (ListViewItem)list.ItemContainerGenerator.ContainerFromItem(row);
            }
            var directory = await SelectRowAsync(Path.Combine(folder, "Folder A"));
            RaiseKey(directory, Key.Enter);
            Check(list.IsVisible && !Control<Button>(window, "BrowseButton").IsVisible,
                "Selecting a directory keeps the current folder and offers no automatic descent");
            var blocked = await SelectRowAsync(shortcut);
            RaiseKey(blocked, Key.Enter);
            await WaitAsync(() => Control<TextBlock>(window, "FolderStatusText").Text.Contains("недоступен"),
                "Blocked shortcut status");
            Check(list.IsVisible && launches == 0, "Shortcut rows never launch a command or resolve a target");

            var keyPolicy = Hook.GetMethod("PreviewControlOwnsKey", BindingFlags.Static | BindingFlags.NonPublic)!;
            foreach (var useKeyboard in new[] { true, false })
            {
                var row = await SelectRowAsync(command);
                foreach (var key in new[] { Key.Space, Key.Down, Key.Up })
                    Check((bool)keyPolicy.Invoke(null, new object[] { key, row })!,
                        "Folder row owns " + key + " without transferring keyboard focus");
                Check(Control<Button>(window, "BrowseButton").IsVisible && list.IsVisible,
                    "Selecting a file merely offers a nested preview");
                if (useKeyboard) RaiseKey(row, Key.Enter);
                else
                {
                    // MouseDoubleClick is a direct event on each control.
                    // Route it to the list with the selected item as the source.
                    list.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
                        { RoutedEvent = System.Windows.Controls.Control.MouseDoubleClickEvent, Source = row });
                }
                await WaitAsync(() => Control<FrameworkElement>(window, "TextView").IsVisible &&
                    Control<TextBox>(window, "PreviewText").Text.Contains("Local command preview fixture"),
                    useKeyboard ? "Enter preview" : "Double-click preview");
                Check(Control<TextBlock>(window, "FileNameText").Text == Path.GetFileName(command) &&
                      !Control<Button>(window, "PinFileButton").IsEnabled && launches == 0 &&
                      Hash(command) == commandHash, "Nested preview reads the selected fixture without Shell actions or edits");
                RaiseKey(window, Key.Back);
                await WaitAsync(() => list.IsVisible && list.SelectedItem is { } selected &&
                    Value(selected, "Name") == Path.GetFileName(command), "Backspace restores the same row");
                Check(window.IsVisible && list.Items.Count == expectedNames.Length && launches == 0,
                    "Backspace returns to the complete folder without a Shell action");
            }

            await ShowAsync(window, empty);
            Check(Control<ListView>(window, "FolderEntriesList").Items.Count == 0 && Control<TextBlock>(window, "FolderEmptyText").IsVisible,
                "Empty folder has a truthful visible empty state");
            Capture(window, Path.Combine(output, "folder-empty.png"));
            await ShowAsync(window, png);
            Check(Control<Border>(window, "RepresentationBar").IsVisible && !Control<TabControl>(window, "PreviewTabs").IsEnabled,
                "PNG keeps the disabled switcher visible");
            await ShowAsync(window, svg);
            var bar = Control<Border>(window, "RepresentationBar");
            var tabs = Control<TabControl>(window, "PreviewTabs");
            await WaitAsync(() => bar.IsVisible && bar.IsEnabled && tabs.IsEnabled, "SVG source probe");
            Check(true, "Valid SVG enables the visual/source switcher");
            tabs.SelectedIndex = 1;
            await WaitAsync(() => Control<FrameworkElement>(window, "SourceView").IsVisible && Control<TextBox>(window, "SourcePreviewText").Text.Contains("<svg", StringComparison.Ordinal), "SVG source representation");
            Check(true, "SVG source switch reveals the original source text");
            tabs.SelectedIndex = 0; await SettleAsync(window);
            Check(Control<FrameworkElement>(window, "ImageView").IsVisible && bar.IsVisible, "SVG can return to its existing visual preview");
            Check(launches == 0, "All folder scenarios complete without launching a Shell command");
        }
        finally
        {
            window.HidePreview();
            typeof(MainWindow).GetMethod("StopOriginLifetimeMonitoring", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
        }
        File.WriteAllText(Path.Combine(output, "measurements.json"), JsonSerializer.Serialize(new { Checks = _checks, Cases = Measurements, Rows = RowMeasurements, Failures }, new JsonSerializerOptions { WriteIndented = true }));
        foreach (var failure in Failures) Console.Error.WriteLine(failure);
        if (Failures.Count > 0) throw new InvalidOperationException($"Folder preview has {Failures.Count} defects");
        Console.WriteLine($"PASS folder preview: {_checks} assertions, {Measurements.Count} native layout cases; captures: {output}");
    }

    private static void MeasureRow(ListViewItem container, object row, ListView list, string scenario)
    {
        var text = Descendants<TextBlock>(container).ToArray();
        var name = text.FirstOrDefault(block => block.Text == Value(row, "Name"));
        var kind = text.FirstOrDefault(block => block.Text == Value(row, "Kind"));
        var size = text.FirstOrDefault(block => block.Text == Value(row, "Size"));
        Check(name is not null && kind is not null && size is not null, scenario + ": row exposes name, kind and size text");
        if (name is null || kind is null || size is null) return;
        var first = Bounds(name, container); var second = Bounds(kind, container); var third = Bounds(size, container);
        Check(first.Right <= second.Left + 1 && second.Right <= third.Left + 1,
            scenario + ": row display fields do not overlap horizontally");
        Check(Math.Abs(first.Top + first.Height / 2 - second.Top - second.Height / 2) <= 1 &&
              Math.Abs(second.Top + second.Height / 2 - third.Top - third.Height / 2) <= 1,
            scenario + ": row display fields share one vertical center line");
        var headers = Descendants<GridViewColumnHeader>(list).Where(header => header.Content is not null)
            .ToDictionary(header => header.Content.ToString()!, header => Descendants<TextBlock>(header)
                .FirstOrDefault(block => block.Text == header.Content.ToString()));
        var headerTexts = new[] { "Имя", "Тип", "Размер" }
            .Select(label => headers.TryGetValue(label, out var block) ? block : null).ToArray();
        Check(headerTexts.All(block => block is not null), scenario + ": all three column headers expose actual rendered text bounds");
        if (headerTexts.Any(block => block is null)) return;
        var headerX = headerTexts.Select(block => Bounds(block!, list).Left).ToArray();
        var rowX = new[] { name, kind, size }.Select(block => Bounds(block, list).Left).ToArray();
        var deltaX = rowX.Zip(headerX, (cell, header) => cell - header).ToArray();
        Check(deltaX.All(delta => Math.Abs(delta) <= 1),
            scenario + ": name, kind and size cell text start on the same x lines as their headers");
        RowMeasurements.Add(new { Scenario = scenario, HeaderTextX = headerX, RowTextX = rowX, DeltaX = deltaX });
    }
    private static void RaiseKey(UIElement target, Key key)
    {
        var source = PresentationSource.FromVisual(target)!;
        var preview = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent, Source = target };
        target.RaiseEvent(preview);
        if (!preview.Handled)
            target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent, Source = target });
    }
    private static async Task ShowAsync(MainWindow window, string path)
    {
        await ((Task)typeof(MainWindow).GetMethod("ShowPreviewAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(window, new object[] { path, true, false, false, false })!).WaitAsync(TimeSpan.FromSeconds(15));
        if (!window.IsVisible || Control<FrameworkElement>(window, "ErrorView").IsVisible)
            throw new InvalidOperationException("Own fixture did not open: " + Control<TextBlock>(window, "ErrorText").Text);
        await SettleAsync(window);
    }
    private static async Task WaitAsync(Func<bool> ready, string label)
    {
        var clock = Stopwatch.StartNew();
        while (!ready()) { if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException(label); await Task.Delay(25); }
    }
    private static async Task SettleAsync(MainWindow window)
    {
        window.UpdateLayout(); await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle); await Task.Delay(160);
    }
    private static string Value(object item, string name) => (string)item.GetType().GetProperty(name)!.GetValue(item)!;
    private static T Control<T>(MainWindow window, string name) where T : FrameworkElement => (T)window.FindName(name);
    private static Rect Bounds(FrameworkElement element, Visual ancestor) => element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));
    private static void Check(bool success, string label) { _checks++; if (!success) Failures.Add("FAIL: " + label); }
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static IDisposable ScaleText(MainWindow window, double factor)
    {
        var values = Descendants<FrameworkElement>((DependencyObject)window.Content).Select(element => element switch
        {
            TextBlock text => (Element: (DependencyObject)text, Property: TextBlock.FontSizeProperty, Size: text.FontSize),
            System.Windows.Controls.Control control => (Element: (DependencyObject)control, Property: System.Windows.Controls.Control.FontSizeProperty, Size: control.FontSize),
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
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static void Capture(MainWindow window, string path)
    {
        var content = (FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(content.ActualWidth), (int)Math.Ceiling(content.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content); Save(bitmap, path);
    }
    private static void WritePng(string path)
    {
        var bytes = new byte[64 * 64 * 4];
        for (var index = 0; index < bytes.Length; index += 4) { bytes[index] = 192; bytes[index + 1] = 136; bytes[index + 2] = 85; bytes[index + 3] = 255; }
        Save(BitmapSource.Create(64, 64, 96, 96, PixelFormats.Bgra32, null, bytes, 64 * 4), path);
    }
    private static void Save(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path); encoder.Save(stream);
    }
}
