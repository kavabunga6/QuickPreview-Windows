using System.Diagnostics;
#if DEBUG
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
#endif

namespace QuickPreview;

public partial class MainWindow
{
#if DEBUG
    private DebugPreviewTiming? _debugPreviewTiming;
    private DispatcherTimer? _debugTimingTimer;
    private EventHandler? _debugTimingFrameHandler;
    private string? _debugPendingExplorerPath;
    private long _debugPendingExplorerAt;
    private long _debugAwaitingSelection;
    private Border? _debugTimingBadge;
    private TextBlock? _debugTimingText;

    private sealed class DebugPreviewTiming
    {
        internal DebugPreviewTiming(string path, CancellationToken token, long startedAt, long? explorerAt)
        { Path = path; Token = token; StartedAt = startedAt; ExplorerAt = explorerAt; }
        internal string Path { get; }
        internal CancellationToken Token { get; }
        internal long StartedAt { get; }
        internal long? ExplorerAt { get; }
        internal DecodeTiming Decoder { get; } = new();
        internal long? WaitEndedAt { get; set; }
        internal long? FileEndedAt { get; set; }
        internal long? PreparedAt { get; set; }
        internal long? FrameAt { get; set; }
        internal bool Failed { get; set; }
        internal bool Finished { get; set; }
    }
#endif

    [Conditional("DEBUG")]
    private void DebugBeginPreview(string path, CancellationToken token)
    {
#if DEBUG
        var now = Stopwatch.GetTimestamp();
        long? explorerAt = string.Equals(path, _debugPendingExplorerPath, StringComparison.OrdinalIgnoreCase) &&
            _debugPendingExplorerAt > 0 && _debugPendingExplorerAt <= now &&
            DebugMilliseconds(_debugPendingExplorerAt, now) <= 30000 ? _debugPendingExplorerAt : null;
        _debugPendingExplorerPath = null;
        _debugPendingExplorerAt = 0;
        DebugFinishPreviousTiming(now);
        _debugPreviewTiming = new DebugPreviewTiming(path, token, now, explorerAt);
        _debugAwaitingSelection = 0;
        DecodeTiming.Current.Value = _debugPreviewTiming.Decoder;
        DebugEnsureTimingBadge();
        if (_debugTimingTimer is null)
        {
            _debugTimingTimer = new DispatcherTimer(DispatcherPriority.Background)
            { Interval = TimeSpan.FromMilliseconds(50) };
            _debugTimingTimer.Tick += DebugTimingTimerTick;
            Closed += (_, _) => DebugCancelPreview();
        }
        _debugTimingBadge!.Visibility = Visibility.Visible;
        DebugUpdateTimingText(_debugPreviewTiming, now);
        _debugTimingTimer.Start();
#endif
    }

    [Conditional("DEBUG")]
    private void DebugAfterCoalescing()
    {
#if DEBUG
        if (_debugPreviewTiming is { Finished: false, PreparedAt: null } timing && DebugTimingIsCurrent(timing))
        {
            timing.WaitEndedAt ??= Stopwatch.GetTimestamp();
            DebugUpdateTimingText(timing, Stopwatch.GetTimestamp());
        }
#endif
    }

    [Conditional("DEBUG")]
    private void DebugAfterMetadata()
    {
#if DEBUG
        if (_debugPreviewTiming is { Finished: false, PreparedAt: null } timing && DebugTimingIsCurrent(timing))
        {
            timing.WaitEndedAt ??= timing.StartedAt;
            timing.FileEndedAt ??= Stopwatch.GetTimestamp();
            DebugUpdateTimingText(timing, Stopwatch.GetTimestamp());
        }
#endif
    }

    [Conditional("DEBUG")]
    private void DebugCompletePreview(bool failed = false)
    {
#if DEBUG
        if (_debugPreviewTiming is not { Finished: false, PreparedAt: null } timing || !DebugTimingIsCurrent(timing)) return;
        DebugDetachTimingFrameHandler();
        timing.PreparedAt = Stopwatch.GetTimestamp();
        timing.Failed = failed;
        DebugUpdateTimingText(timing, timing.PreparedAt.Value);
        // This is the first WPF composition callback after content preparation,
        // a rendering proxy rather than a monitor/GPU presentation timestamp.
        EventHandler handler = null!;
        handler = (_, _) => DebugObserveTimingFrame(timing, handler);
        _debugTimingFrameHandler = handler;
        CompositionTarget.Rendering += handler;
#endif
    }

    [Conditional("DEBUG")]
    private void DebugCancelPreview()
    {
#if DEBUG
        DebugFinishPreviousTiming(Stopwatch.GetTimestamp());
        _debugPendingExplorerPath = null;
        _debugPendingExplorerAt = 0;
        _debugAwaitingSelection = 0;
        if (_debugTimingBadge is { } badge) badge.Visibility = Visibility.Collapsed;
#endif
    }

#if DEBUG
    internal bool DebugNoteExplorerSelection(string path, long stopwatchTimestamp)
    {
        var now = Stopwatch.GetTimestamp();
        if (string.IsNullOrWhiteSpace(path) || string.Equals(path, _currentPath, StringComparison.OrdinalIgnoreCase) ||
            stopwatchTimestamp <= 0 || stopwatchTimestamp > now || DebugMilliseconds(stopwatchTimestamp, now) > 30000) return false;
        _debugPendingExplorerPath = path;
        _debugPendingExplorerAt = stopwatchTimestamp;
        return true;
    }

    internal void DebugWaitForExplorer(long observedAt)
    {
        _debugAwaitingSelection = observedAt;
        _debugTimingTimer?.Start();
    }

    internal void DebugSelectionReadFinished()
    {
        if (_debugAwaitingSelection == 0) return;
        _debugAwaitingSelection = 0;
        if (_debugPreviewTiming is { Finished: true } timing && _debugTimingText is not null)
        {
            DebugUpdateTimingText(timing, timing.FrameAt ?? Stopwatch.GetTimestamp());
            _debugTimingTimer?.Stop();
        }
    }

    private void DebugEnsureTimingBadge()
    {
        if (_debugTimingBadge is not null) return;
        // Keep the entire diagnostic visual tree out of Release XAML/BAML.
        // Debug creates this input-transparent overlay on the first request.
        var text = new TextBlock
        {
            Name = "DebugTimingText", FontFamily = new System.Windows.Media.FontFamily("Consolas,Segoe UI"),
            FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap
        };
        System.Windows.Documents.Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
        var badge = new Border
        {
            Name = "DebugTimingBadge", Visibility = Visibility.Collapsed,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right, VerticalAlignment = System.Windows.VerticalAlignment.Top,
            Margin = new Thickness(10), Padding = new Thickness(10, 7, 10, 7),
            MaxWidth = 400, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            IsHitTestVisible = false, Child = text
        };
        badge.SetResourceReference(Border.BackgroundProperty, "CardBackgroundBrush");
        badge.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");
        System.Windows.Controls.Panel.SetZIndex(badge, 200);
        ((Grid)PreviewContentHost.Child).Children.Add(badge);
        RegisterName(text.Name, text);
        RegisterName(badge.Name, badge);
        _debugTimingText = text;
        _debugTimingBadge = badge;
    }

    private bool DebugTimingIsCurrent(DebugPreviewTiming timing)
    {
        if (!ReferenceEquals(timing, _debugPreviewTiming) || timing.Token.IsCancellationRequested ||
            !string.Equals(timing.Path, _currentPath, StringComparison.OrdinalIgnoreCase)) return false;
        try { return _previewCancellation?.Token == timing.Token; }
        catch (ObjectDisposedException) { return false; }
    }

    private void DebugTimingTimerTick(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        if (_debugAwaitingSelection != 0 && _debugTimingText is not null)
        {
            var age = DebugMilliseconds(_debugAwaitingSelection, now);
            if (age >= 30000) DebugSelectionReadFinished();
            else
            {
                if (age >= 200) _debugTimingText.Text = $"Ожидание Проводника · {DebugFormatMilliseconds(age)} мс";
                return;
            }
        }
        if (_debugPreviewTiming is not { Finished: false } timing) { _debugTimingTimer?.Stop(); return; }
        if (!DebugTimingIsCurrent(timing)) { DebugFinishPreviousTiming(now); return; }
        // Minimized/never-presented content must not retain a static rendering
        // subscription forever. Preparation is still distinct from a frame.
        if (timing.PreparedAt is { } prepared && DebugMilliseconds(prepared, now) >= 2000)
        {
            DebugDetachTimingFrameHandler();
            DebugFinishTiming(timing, timing.Failed ? "error-no-frame" : "ready-no-frame", now);
            return;
        }
        DebugUpdateTimingText(timing, now);
    }

    private void DebugObserveTimingFrame(DebugPreviewTiming timing, EventHandler handler)
    {
        if (timing.Finished || !DebugTimingIsCurrent(timing))
        {
            CompositionTarget.Rendering -= handler;
            if (ReferenceEquals(_debugTimingFrameHandler, handler)) _debugTimingFrameHandler = null;
            if (!timing.Finished) DebugFinishTiming(timing, "canceled", Stopwatch.GetTimestamp());
            return;
        }
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        CompositionTarget.Rendering -= handler;
        if (ReferenceEquals(_debugTimingFrameHandler, handler)) _debugTimingFrameHandler = null;
        timing.FrameAt = Stopwatch.GetTimestamp();
        DebugFinishTiming(timing, timing.Failed ? "error" : "ready", timing.FrameAt.Value);
    }

    private void DebugFinishPreviousTiming(long now)
    {
        DebugDetachTimingFrameHandler();
        _debugTimingTimer?.Stop();
        if (_debugPreviewTiming is { Finished: false } timing) DebugFinishTiming(timing, "canceled", now);
    }

    private void DebugDetachTimingFrameHandler()
    {
        if (_debugTimingFrameHandler is not { } handler) return;
        CompositionTarget.Rendering -= handler;
        _debugTimingFrameHandler = null;
    }

    private void DebugFinishTiming(DebugPreviewTiming timing, string status, long now)
    {
        if (timing.Finished) return;
        timing.Finished = true;
        if (PreviewDebugLog.Enabled)
        {
            var (wait, file, processing) = DebugStageMilliseconds(timing, timing.PreparedAt ?? now);
            var decoder = timing.Decoder;
            PreviewDebugLog.Write(new PreviewDebugTimingEntry(DateTime.UtcNow, DebugFileId(timing.Path), status,
                DebugMilliseconds(timing.StartedAt, now), timing.PreparedAt is { } prepared ? DebugMilliseconds(timing.StartedAt, prepared) : null,
                wait, file, processing,
                timing.FrameAt is { } frame ? DebugMilliseconds(timing.StartedAt, frame) : null,
                timing.FrameAt is { } end && timing.PreparedAt is { } ready ? DebugMilliseconds(ready, end) : null,
                timing.FrameAt is { } shown && timing.ExplorerAt is { } origin ? DebugMilliseconds(origin, shown) : null,
                ExplorerToRequestMs: timing.ExplorerAt is { } signal ? DebugMilliseconds(signal, timing.StartedAt) : null,
                QueueMs: DecodeTiming.Duration(decoder.Queued, decoder.Acquired),
                StartMs: DecodeTiming.Duration(decoder.Acquired, decoder.Started),
                WorkerMs: DecodeTiming.Duration(decoder.Started, decoder.Exited),
                TransferMs: DecodeTiming.Duration(decoder.Exited, decoder.Transferred),
                CacheHit: decoder.CacheHit, JoinedPrefetch: decoder.Joined, SharedPixels: decoder.SharedPixels));
        }
        if (ReferenceEquals(timing, _debugPreviewTiming))
        {
            if (_debugAwaitingSelection == 0) _debugTimingTimer?.Stop();
            DebugUpdateTimingText(timing, now, status);
        }
    }

    private void DebugUpdateTimingText(DebugPreviewTiming timing, long now, string? status = null)
    {
        var (wait, file, processing) = DebugStageMilliseconds(timing, timing.PreparedAt ?? now);
        var prepared = DebugMilliseconds(timing.StartedAt, timing.PreparedAt ?? now);
        var decoder = timing.Decoder;
        var stage = timing.WaitEndedAt is null ? "окно/ожидание" : timing.FileEndedAt is null ? "файл" :
            decoder.Stage.Length == 0 ? "обработка" : decoder.Stage;
        var state = status == "canceled" ? $"Отменено: {DebugFormatMilliseconds(DebugMilliseconds(timing.StartedAt, now))} мс" :
            $"{(timing.Failed ? "Ошибка" : "Подготовка")}: {DebugFormatMilliseconds(prepared)} мс";
        state += timing.FrameAt is { } frame ? $" · кадр: {DebugFormatMilliseconds(DebugMilliseconds(timing.StartedAt, frame))} мс" :
            timing.PreparedAt is null ? $" ({stage})" : timing.Finished ? " · кадр не зафиксирован" : " · кадр: …";
        var details = $"окно/ожидание {DebugFormatMilliseconds(wait)} · файл {DebugFormatMilliseconds(file)} · обработка {DebugFormatMilliseconds(processing)} мс";
        var origin = "";
        if (timing.ExplorerAt is { } selection && (timing.FrameAt.HasValue || !timing.Finished))
        {
            var end = timing.FrameAt.HasValue ? "кадр" : "сейчас";
            origin = $"Проводник → {end}: {DebugFormatMilliseconds(DebugMilliseconds(selection, timing.FrameAt ?? now))} мс" +
                $" · до запроса {DebugFormatMilliseconds(DebugMilliseconds(selection, timing.StartedAt))} мс\n";
        }
        var trace = decoder.CacheHit ? decoder.Joined ? "Предзагрузка → кэш" : "Кэш" :
            DecodeTiming.Duration(decoder.Started, decoder.Exited) is { } worker
                ? $"очередь {DecodeTiming.Duration(decoder.Queued, decoder.Acquired):0} · декодер {worker:0} · {(decoder.SharedPixels ? "память" : "чтение")} {DecodeTiming.Duration(decoder.Exited, decoder.Transferred):0} мс" : "";
        if (_debugTimingText is { } text)
            text.Text = origin + state + "\n" + details + (trace.Length == 0 ? "" : "\n" + trace);
    }

    private static (double Wait, double File, double Processing) DebugStageMilliseconds(DebugPreviewTiming timing, long now)
    {
        var waitEnd = timing.WaitEndedAt ?? now;
        var fileEnd = timing.FileEndedAt ?? now;
        return (DebugMilliseconds(timing.StartedAt, waitEnd),
            timing.WaitEndedAt is null ? 0 : DebugMilliseconds(waitEnd, fileEnd),
            timing.FileEndedAt is null ? 0 : DebugMilliseconds(fileEnd, now));
    }

    private static double DebugMilliseconds(long started, long ended) =>
        Math.Round(Math.Max(0, ended - started) * 1000d / Stopwatch.Frequency, 3);
    private static string DebugFormatMilliseconds(double value) => value.ToString("0", CultureInfo.CurrentCulture);
    // Salted per process. The same request can be correlated within one run
    // without storing a name or a stable fingerprint of a private document.
    private static readonly byte[] DebugSalt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
    private static string DebugFileId(string path) => Convert.ToHexString(
        System.Security.Cryptography.HMACSHA256.HashData(DebugSalt, System.Text.Encoding.UTF8.GetBytes(path)).AsSpan(0, 8));
#endif
}
