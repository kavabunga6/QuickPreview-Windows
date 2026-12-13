using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace QuickPreview;

public partial class MainWindow
{
    private Task? _videoInitializationTask;
    private WebmSession? _webm;
    private bool _webmLoading;

    private async Task LoadWebmAsync(string path, CancellationToken token)
    {
        _webmLoading = true;
        WebmSession? session = null;
        try
        {
            PrepareHiddenBrowserView(VideoView);
            await EnsureBrowserAsync(VideoWebView, token);
            token.ThrowIfCancellationRequested();
            ResumeBrowser(VideoWebView);
            session = new WebmSession(VideoWebView.CoreWebView2, path);
            _webm = session;
            session.Changed = type =>
            {
                if (token.IsCancellationRequested || !ReferenceEquals(_webm, session)) return;
                switch (type)
                {
                    case "ended": HandleMediaEnded(); break;
                    case "error":
                        StopMedia();
                        ShowError(WebmSession.PlaybackError);
                        break;
                    case "time": UpdateWebmPosition(session); break;
                }
            };
            await session.InitializeAsync(token);
            token.ThrowIfCancellationRequested();
            ConfigureMedia(false, VideoPositionSlider, VideoTimeText, VideoPlayPauseButton);
            ApplyVolumeState();
            SyncVolumeControls();
            UpdateWebmPosition(session);
            ShowOnly(VideoView);
            // Chromium can defer loading media until its host becomes visible.
            // Never make showing the window depend on the first video frame.
            PlayPreparedMedia(session.Start);
        }
        catch (Exception error)
        {
            if (ReferenceEquals(_webm, session)) _webm = null;
            session?.Dispose();
            token.ThrowIfCancellationRequested();
            // Retain the Windows player on systems without a working WebView2 runtime.
            if (IsBrowserFailure(error) && session is null) LoadVideo(path);
            else if (error is TimeoutException) throw new IOException("Видео не ответило вовремя.", error);
            else throw;
        }
        finally
        {
            if (_previewCancellation?.Token == token) _webmLoading = false;
            QueueBrowserResourceUpdate();
        }
    }

    private void UpdateWebmPosition(WebmSession session)
    {
        if (!_hasActiveMedia || _usingAudioPlayer) return;
        // A screen recording may have no duration until the last frame.
        if (!_userSeeking)
        {
            var limit = session.Duration > TimeSpan.Zero ? session.Duration : session.Buffered;
            VideoPositionSlider.IsEnabled = limit > TimeSpan.Zero;
            _syncingPosition = true;
            try { VideoPositionSlider.Maximum = limit > TimeSpan.Zero ? limit.TotalSeconds : 1; }
            finally { _syncingPosition = false; }
        }
        UpdateMediaPosition();
    }

    private sealed class WebmSession : IDisposable
    {
        public const string PlaybackError = "Не удалось воспроизвести WebM. Файл повреждён или его кодек не поддерживается.";
        private readonly CoreWebView2 _core;
        private readonly string _id = Guid.NewGuid().ToString("N");
        private readonly string _player;
        private readonly string _source;
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _disposed;
        public Action<string>? Changed { get; set; }
        public TimeSpan Position { get; private set; }
        public TimeSpan Duration { get; private set; }
        public TimeSpan Buffered { get; private set; }

        public WebmSession(CoreWebView2 core, string path)
        {
            _core = core;
            _player = new Uri(Path.Combine(AppContext.BaseDirectory, "assets", "video-viewer", "player.html")).AbsoluteUri + "?" + _id;
            _source = new Uri(path, UriKind.Absolute).AbsoluteUri;
        }

        public async Task InitializeAsync(CancellationToken token)
        {
            // Navigate only to our fixed page. The selected file is data for the
            // video element, even if HTML has been renamed to .webm.
            _core.Settings.AreDevToolsEnabled = false;
            _core.Settings.AreDefaultContextMenusEnabled = false;
            _core.Settings.IsStatusBarEnabled = false;
            _core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            _core.Settings.IsZoomControlEnabled = false;
            _core.NavigationStarting += Starting;
            _core.NavigationCompleted += Completed;
            _core.NewWindowRequested += NewWindow;
            _core.PermissionRequested += Permission;
            _core.WebMessageReceived += Receive;
            _core.IsMuted = true;
            _core.Navigate(_player);
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }

        private void Starting(object? sender, CoreWebView2NavigationStartingEventArgs args) =>
            args.Cancel = args.Uri != _player && args.Uri != "about:blank";

        private void Completed(object? sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (!args.IsSuccess && args.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                _ready.TrySetException(new IOException("Не удалось открыть встроенный видеоплеер."));
        }

        private static void NewWindow(object? sender, CoreWebView2NewWindowRequestedEventArgs args) => args.Handled = true;

        private void Permission(object? sender, CoreWebView2PermissionRequestedEventArgs args)
        {
            args.State = args.PermissionKind == CoreWebView2PermissionKind.Autoplay && _core.Source == _player
                ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
        }

        private static TimeSpan ReadTime(JsonElement message, string field) =>
            message.TryGetProperty(field, out var item) && item.ValueKind == JsonValueKind.Number &&
            item.TryGetDouble(out var value) && value >= 0 && value < TimeSpan.MaxValue.TotalSeconds
                ? TimeSpan.FromSeconds(value) : TimeSpan.Zero;

        private void Receive(object? sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (_disposed || args.Source != _player) return;
            using var json = JsonDocument.Parse(args.WebMessageAsJson);
            var data = json.RootElement;
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("session", out var id) ||
                id.ValueKind != JsonValueKind.String || id.GetString() != _id ||
                !data.TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String) return;
            var type = kind.GetString();
            if (type == "ready")
            {
                _ready.TrySetResult();
                return;
            }
            if (type == "error") { Fail(); return; }
            Position = ReadTime(data, "position");
            Duration = ReadTime(data, "duration");
            Buffered = ReadTime(data, "buffered");
            if (type is "time" or "ended") Changed?.Invoke(type);
        }

        private void Fail()
        {
            if (!_ready.TrySetException(new IOException(PlaybackError)) && !_disposed)
                Changed?.Invoke("error");
        }

        private void Send(object message)
        {
            if (_disposed) return;
            try { _core.PostWebMessageAsJson(JsonSerializer.Serialize(message)); }
            catch (Exception error) when (IsBrowserFailure(error)) { Fail(); }
        }

        public void Start() => _ = PlayAsync(_source);
        public void Play() => _ = PlayAsync(null);

        private async Task PlayAsync(string? source)
        {
            if (_disposed) return;
            try
            {
                // Dispatch the play gesture directly from the host. A posted message
                // can lose user activation and Chromium will reject unmuted play().
                var arguments = JsonSerializer.Serialize(new[] { _id, source });
                await _core.ExecuteScriptAsync("window.play(..." + arguments + ")");
            }
            catch (Exception error) when (IsBrowserFailure(error)) { if (!_disposed) Fail(); }
        }

        public void Pause() => Send(new { session = _id, type = "pause" });
        public void Seek(TimeSpan position)
        {
            Position = position;
            Send(new { session = _id, type = "seek", seconds = position.TotalSeconds });
        }

        public void Volume(double volume, bool muted)
        {
            Send(new { session = _id, type = "volume", volume, muted });
            try { _core.IsMuted = muted; }
            catch (Exception error) when (IsBrowserFailure(error)) { Fail(); }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Changed = null;
            _ready.TrySetCanceled();
            try
            {
                _core.WebMessageReceived -= Receive;
                _core.PermissionRequested -= Permission;
                _core.NewWindowRequested -= NewWindow;
                _core.NavigationStarting -= Starting;
                _core.NavigationCompleted -= Completed;
                _core.IsMuted = true;
                _core.Stop();
                _core.Navigate("about:blank");
            }
            catch (Exception error) when (IsBrowserFailure(error)) { }
        }
    }
}
