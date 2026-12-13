using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace QuickPreview;

/// <summary>One playback session, independent of preview layout and Explorer selection.</summary>
internal sealed class MediaController
{
    private enum Source { None, Audio, WindowsVideo, Webm }

    private readonly MediaPlayer _audio = new();
    private readonly MediaElement _video;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private WebmSession? _webm;
    private Source _source;

    internal event Action? Changed;
    internal event Action<string>? Failed;

    internal bool IsActive => _source != Source.None;
    internal bool IsAudio => _source == Source.Audio;
    internal bool HasWebm => _webm is not null;
    internal bool IsPlaying => _timer.IsEnabled;
    internal bool IsPending { get; private set; }
    internal double Volume { get; private set; } = 0.8;
    internal bool IsMuted { get; private set; }

    internal TimeSpan Position => _source switch
    {
        Source.Audio => _audio.Position,
        Source.WindowsVideo => _video.Position,
        Source.Webm => _webm!.Position,
        _ => TimeSpan.Zero
    };

    internal TimeSpan Duration
    {
        get
        {
            if (_webm is not null) return _webm.Duration;
            if (!IsActive) return TimeSpan.Zero;
            var duration = IsAudio ? _audio.NaturalDuration : _video.NaturalDuration;
            return duration.HasTimeSpan ? duration.TimeSpan : TimeSpan.Zero;
        }
    }

    // Some screen recordings have no declared duration. Allow scrubbing within
    // buffered footage without reporting that range as the full running time.
    internal TimeSpan SeekLimit => _webm is { Duration.Ticks: 0 } ? _webm.Buffered : Duration;

    internal MediaController(MediaElement video)
    {
        _video = video;
        _timer.Tick += (_, _) => Changed?.Invoke();
        _audio.MediaOpened += (_, _) => { if (IsAudio) Opened(); };
        _audio.MediaEnded += (_, _) => { if (IsAudio) Ended(); };
        _audio.MediaFailed += (_, e) => { if (IsAudio) WindowsFailed(e.ErrorException); };
        _video.MediaOpened += (_, _) => { if (IsWindowsVideo) Opened(); };
        _video.MediaEnded += (_, _) => { if (IsWindowsVideo) Ended(); };
        _video.MediaFailed += (_, e) => { if (IsWindowsVideo) WindowsFailed(e.ErrorException); };
    }

    private bool IsWindowsVideo => _source == Source.WindowsVideo && _video.Source is not null;

    internal void PrepareAudio(string path)
    {
        Prepare(Source.Audio);
        _audio.Open(new Uri(path, UriKind.Absolute));
    }

    internal void PrepareVideo(string path)
    {
        Prepare(Source.WindowsVideo);
        _video.Source = new Uri(path, UriKind.Absolute);
    }

    internal async Task PrepareWebmAsync(WebmSession session, CancellationToken token)
    {
        _webm = session;
        session.Changed = type =>
        {
            if (token.IsCancellationRequested || !ReferenceEquals(_webm, session)) return;
            switch (type)
            {
                case "ended": Ended(); break;
                case "error": Failed?.Invoke(WebmSession.PlaybackError); break;
                case "time": Changed?.Invoke(); break;
            }
        };
        try
        {
            await session.InitializeAsync(token);
            token.ThrowIfCancellationRequested();
            Prepare(Source.Webm);
        }
        catch
        {
            // A superseded initialization must never stop its successor.
            if (ReferenceEquals(_webm, session)) Stop();
            throw;
        }
    }

    private void Prepare(Source source)
    {
        _source = source;
        IsPending = true;
        ApplyVolume();
    }

    private void WindowsFailed(Exception error) =>
        Failed?.Invoke($"Windows не смогла воспроизвести этот формат.\n{error.Message}");

    private void Opened()
    {
        if (IsPlaying) Play();
        Changed?.Invoke();
    }

    internal void CancelPending() => IsPending = false;

    internal void StartPending()
    {
        if (!IsPending || !IsActive) return;
        IsPending = false;
        if (_webm is not null) _webm.Start();
        else Play();
        if (IsActive) _timer.Start();
        Changed?.Invoke();
    }

    internal void TogglePlayback()
    {
        if (!IsActive || IsPending) return;
        if (IsPlaying) Pause();
        else
        {
            Play();
            if (IsActive) _timer.Start();
        }
        Changed?.Invoke();
    }

    private void Play()
    {
        if (IsAudio) _audio.Play();
        else if (_webm is not null) _webm.Play();
        else _video.Play();
    }

    private void Pause()
    {
        _timer.Stop();
        if (IsAudio) _audio.Pause();
        else if (_webm is not null) _webm.Pause();
        else _video.Pause();
    }

    private void Ended()
    {
        if (!IsActive) return;
        Seek(TimeSpan.Zero);
        Pause();
        Changed?.Invoke();
    }

    internal void Seek(TimeSpan position)
    {
        if (IsAudio) _audio.Position = position;
        else if (_webm is not null) _webm.Seek(position);
        else if (IsWindowsVideo) _video.Position = position;
    }

    internal void Skip(double seconds)
    {
        if (!IsActive) return;
        Seek(TimeSpan.FromSeconds(Math.Clamp(Position.TotalSeconds + seconds, 0, SeekLimit.TotalSeconds)));
        Changed?.Invoke();
    }

    internal void ToggleMute()
    {
        IsMuted = !IsMuted;
        if (!IsMuted && Volume <= 0.001) Volume = 0.5;
        ApplyVolume();
    }

    internal void SetVolume(double volume)
    {
        Volume = Math.Clamp(volume, 0, 1);
        IsMuted = Volume <= 0.001;
        ApplyVolume();
    }

    private void ApplyVolume()
    {
        _audio.Volume = _video.Volume = Volume;
        _audio.IsMuted = _video.IsMuted = IsMuted;
        _webm?.Volume(Volume, IsMuted);
    }

    internal void Stop()
    {
        _timer.Stop();
        IsPending = false;
        var source = _source;
        _source = Source.None;
        var session = _webm;
        _webm = null;
        session?.Dispose();
        if (source == Source.Audio)
        {
            _audio.Stop();
            _audio.Close();
        }
        else if (source == Source.WindowsVideo)
        {
            _video.Stop();
            _video.Source = null;
        }
    }
}
