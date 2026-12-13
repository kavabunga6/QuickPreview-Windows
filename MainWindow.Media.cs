using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QuickPreview;

public partial class MainWindow
{
    private readonly MediaController _media;
    private bool _syncingPosition;
    private bool _userSeeking;
    private bool _updatingVolumeControls;

    private Slider ActiveSlider => _media.IsAudio ? AudioPositionSlider : VideoPositionSlider;

    private void LoadAudio(string path, long length, CancellationToken token)
    {
        ResetAudioArtwork();
        AudioTitleText.Text = Path.GetFileNameWithoutExtension(path);
        AudioFormatText.Text = $"{Path.GetExtension(path).TrimStart('.').ToUpperInvariant()}  •  {FileSize.Format(length)}";
        AudioDurationText.Text = "0:00";
        AudioDurationHeroText.Text = "—:—";
        _media.PrepareAudio(path);
        PresentMedia();
        _ = LoadArtworkAsync(path, token);
    }

    private async Task LoadArtworkAsync(string path, CancellationToken token)
    {
        BitmapSource? artwork;
        try { artwork = await IsolatedPreviewWorker.TryGetThumbnailAsync(path, 512, token); }
        catch (OperationCanceledException) { return; }
        if (token.IsCancellationRequested || !_media.IsAudio || artwork is null ||
            !string.Equals(Preview.RequestedPath, path, StringComparison.OrdinalIgnoreCase)) return;

        AudioArtworkBorder.Background = new ImageBrush(artwork)
        {
            Stretch = Stretch.UniformToFill,
            AlignmentX = AlignmentX.Center,
            AlignmentY = AlignmentY.Center
        };
        AudioFallbackIcon.Visibility = Visibility.Collapsed;
    }

    private void ResetAudioArtwork()
    {
        AudioArtworkBorder.SetResourceReference(Border.BackgroundProperty, "AccentSoftBrush");
        AudioFallbackIcon.Visibility = Visibility.Visible;
    }

    private void LoadVideo(string path)
    {
        _media.PrepareVideo(path);
        PresentMedia();
    }

    private void PresentMedia()
    {
        if (!_media.IsActive) return;
        UpdateMediaPosition();
        ShowOnly(_media.IsAudio ? AudioView : VideoView);
        if (!Preview.WaitingForExplorer) _media.StartPending();
    }

    private void StopMedia()
    {
        _media.Stop();
        VideoWebView.Visibility = Visibility.Hidden;
        _userSeeking = false;
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e) => _media.TogglePlayback();

    private void SkipBackwardButton_Click(object sender, RoutedEventArgs e) => _media.Skip(-15);

    private void SkipForwardButton_Click(object sender, RoutedEventArgs e) => _media.Skip(15);

    private void UpdateMediaPosition()
    {
        if (!_media.IsActive) return;
        var slider = ActiveSlider;
        if (!_userSeeking)
        {
            var limit = _media.SeekLimit;
            _syncingPosition = true;
            try
            {
                slider.IsEnabled = !_media.HasWebm || limit > TimeSpan.Zero;
                slider.Maximum = limit > TimeSpan.Zero ? limit.TotalSeconds : 1;
                slider.Value = Math.Clamp(_media.Position.TotalSeconds, slider.Minimum, slider.Maximum);
            }
            finally { _syncingPosition = false; }
        }
        var play = _media.IsAudio ? AudioPlayPauseButton : VideoPlayPauseButton;
        play.Content = _media.IsPlaying || _media.IsPending ? "\uE769" : "\uE768";
        UpdateMediaTime(slider.Value);
    }

    private void UpdateMediaTime(double seconds)
    {
        var current = FormatTime(TimeSpan.FromSeconds(seconds));
        var total = _media.Duration;
        if (_media.IsAudio)
        {
            AudioTimeText.Text = current;
            AudioDurationText.Text = FormatTime(total);
            AudioDurationHeroText.Text = total > TimeSpan.Zero ? FormatTime(total) : "—:—";
        }
        else
        {
            var duration = _media.HasWebm && total == TimeSpan.Zero ? "–:––" : FormatTime(total);
            VideoTimeText.Text = $"{current} / {duration}";
        }
    }

    private static string FormatTime(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");

    private void MediaPositionSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_media is null || _syncingPosition || !_media.IsActive || sender != ActiveSlider) return;
        if (!_userSeeking) _media.Seek(TimeSpan.FromSeconds(e.NewValue));
        UpdateMediaTime(e.NewValue);
    }

    private void MediaSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_media.IsActive || sender != ActiveSlider) return;
        _userSeeking = IsSliderThumb(e.OriginalSource as DependencyObject);
        if (!_userSeeking) SetSliderFromPointer(ActiveSlider, e);
    }

    private void MediaSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_media.IsActive || sender != ActiveSlider) return;
        if (_userSeeking) _media.Seek(TimeSpan.FromSeconds(ActiveSlider.Value));
        _userSeeking = false;
        UpdateMediaPosition();
    }

    private static bool IsSliderThumb(DependencyObject? source)
    {
        for (; source is not null; source = VisualTreeHelper.GetParent(source))
            if (source is Thumb) return true;
        return false;
    }

    private static void SetSliderFromPointer(Slider slider, MouseButtonEventArgs e)
    {
        if (slider.ActualWidth <= 0) return;
        var ratio = Math.Clamp(e.GetPosition(slider).X / slider.ActualWidth, 0, 1);
        slider.Value = slider.Minimum + (slider.Maximum - slider.Minimum) * ratio;
        e.Handled = true;
    }

    private void MuteButton_Click(object sender, RoutedEventArgs e)
    {
        _media.ToggleMute();
        SyncVolumeControls();
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingVolumeControls) return;
        _media.SetVolume(e.NewValue);
        SyncVolumeControls();
    }

    private void VolumeSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Slider slider && !IsSliderThumb(e.OriginalSource as DependencyObject))
            SetSliderFromPointer(slider, e);
    }

    private void VolumeSlider_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not Slider slider) return;
        slider.Value = Math.Clamp(slider.Value + Math.Sign(e.Delta) * 0.05, slider.Minimum, slider.Maximum);
        e.Handled = true;
    }

    private void SyncVolumeControls()
    {
        _updatingVolumeControls = true;
        try { AudioVolumeSlider.Value = VideoVolumeSlider.Value = _media.Volume; }
        finally { _updatingVolumeControls = false; }
        AudioMuteButton.Content = VideoMuteButton.Content = _media.IsMuted ? "\uE74F" : "\uE767";
        AudioMuteButton.ToolTip = VideoMuteButton.ToolTip = _media.IsMuted ? "Включить звук" : "Выключить звук";
    }
}
