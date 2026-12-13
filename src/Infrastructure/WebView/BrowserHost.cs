using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Browser = Microsoft.Web.WebView2.Wpf.WebView2CompositionControl;

namespace QuickPreview;

// One slot per preview type. The slot outlives the controller across idle cleanup
// and crashes. A cancelled file must never reset a newer file's controller.
internal sealed class BrowserHost
{
    internal static readonly TimeSpan StartBudget = TimeSpan.FromSeconds(12);
    private readonly Window _window;
    private readonly Grid _parent;
    private readonly Func<bool> _loading;
    private readonly Func<bool>? _active;
    private readonly Action<Browser> _replace;

    internal Browser Control { get; private set; }
    internal FrameworkElement View { get; }
    internal bool Loading => _loading();
    internal bool Active => _active?.Invoke() ?? true;
    private Task? _initialization;

    internal BrowserHost(Window window, Browser control, Func<bool> loading, Action<Browser> replace,
        FrameworkElement? view = null, Func<bool>? active = null)
    {
        _window = window;
        Control = control;
        _parent = (Grid)control.Parent;
        View = view ?? _parent;
        _loading = loading;
        _active = active;
        _replace = replace;
        // A composition control can capture frames on layout even before CoreWebView2 exists.
        _parent.Children.Remove(control);
    }

    internal static bool IsBrowserFailure(Exception error) => error is WebView2RuntimeNotFoundException or
        InvalidOperationException or COMException or DllNotFoundException or BadImageFormatException or
        FileNotFoundException or TimeoutException or NotSupportedException;

    internal async Task EnsureAsync(Func<BrowserHost, Task> start, CancellationToken token)
    {
        var browser = Control;
        if (browser.Parent is null)
        {
            _parent.Children.Add(browser);
            _window.UpdateLayout();
        }
        // Only this wait belongs to the file. Shared creation has its own timeout.
        var initialization = _initialization ??= start(this);
        try
        {
            await initialization.WaitAsync(StartBudget, token);
            if (Control != browser) throw new InvalidOperationException("Просмотрщик уже заменён.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _ = ObserveAbandonedStartAsync(browser, initialization);
            throw;
        }
        catch (Exception exception)
        {
            ResetFailedStart(browser, initialization);
            throw new InvalidOperationException("Не удалось запустить встроенный просмотрщик.", exception);
        }
    }

    private async Task ObserveAbandonedStartAsync(Browser browser, Task initialization)
    {
        try { await initialization; }
        catch { ResetFailedStart(browser, initialization); }
    }

    private void ResetFailedStart(Browser browser, Task initialization)
    {
        if (Control == browser && _initialization == initialization && !_window.Dispatcher.HasShutdownStarted)
            Reset();
    }

    internal void Reset()
    {
        var failed = Control;
        if (failed.Parent is null) return;
        var fresh = new Browser { Name = failed.Name };
        _replace(fresh);
        Control = fresh;
        _initialization = null;
        _window.UnregisterName(failed.Name);
        _parent.Children.Remove(failed);
        try { failed.Dispose(); } catch (Exception error) when (IsBrowserFailure(error)) { }
        _window.RegisterName(fresh.Name, fresh);
    }
}
