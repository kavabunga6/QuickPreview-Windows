using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Browser = Microsoft.Web.WebView2.Wpf.WebView2CompositionControl;

internal static partial class Program
{
    private static async Task CheckWebmAsync(string fixtures)
    {
        var vp8 = Path.Combine(AppContext.BaseDirectory, "webm", "vp8-vorbis.webm");
        var vp9 = Path.Combine(fixtures, "Клип #2 с пробелами.WEBM");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "webm", "vp9-opus.webm"), vp9);
        // Screen recordings can omit the Segment Info duration. Replace the
        // eight-byte Duration element with a Void of the same encoded length.
        var recording = Path.Combine(fixtures, "recording.webm");
        var data = File.ReadAllBytes(vp8);
        var offset = data.AsSpan().IndexOf(new byte[] { 0x44, 0x89, 0x88 });
        Check(offset >= 0, "VP8 fixture contains a duration");
        data[offset] = 0xec;
        data[offset + 1] = 0x89;
        File.WriteAllBytes(recording, data);
        var broken = Path.Combine(fixtures, "broken.webm");
        File.WriteAllText(broken, "Invalid WebM data");
        var text = Path.Combine(fixtures, "after-video.txt");
        File.WriteAllText(text, "Newest selection");
        var position = Element<Slider>("VideoPositionSlider");
        var volume = Element<Slider>("VideoVolumeSlider");
        var originalVolume = volume.Value;
        var timer = (DispatcherTimer)Field("_mediaTimer").GetValue(window)!;
        Browser Viewer() => Element<Browser>("VideoWebView");
        void Toggle() => Invoke("PlayPauseButton_Click", window, new RoutedEventArgs());

        // Both generated clips have silent audio. Keep the WebView itself muted
        // separately so testing the HTML volume controls cannot produce sound.
        async Task ExpectVideoAsync(CoreWebView2 core, string condition, string message)
        {
            var script = $"(v => !!v && ({condition}))(document.querySelector('video'))";
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(5))
            {
                if (await core.ExecuteScriptAsync(script).WaitAsync(TimeSpan.FromSeconds(3)) == "true")
                {
                    Check(!window.IsVisible, message + " must keep the window hidden");
                    return;
                }
                await Task.Delay(35);
            }
            var state = await core.ExecuteScriptAsync(
                "(v => v && [v.readyState,v.paused,v.currentTime,v.duration,v.videoWidth,v.videoHeight,v.volume,v.muted,v.error?.code])(document.querySelector('video'))");
            throw new InvalidOperationException($"{message}, view={View()}, video={state}");
        }

        // A hidden HWND cannot activate or draw on the desktop. Enable only the
        // WebView child compositor, as in GithubScreenshots, to exercise playback.
        CoreWebView2Controller? activeController = null;
        void HideController()
        {
            if (activeController is null) return;
            activeController.IsVisible = false;
            activeController = null;
        }

        void StartHidden()
        {
            var web = typeof(Browser).GetField("m_webview2Base", Flags)?.GetValue(Viewer());
            if (web?.GetType().GetProperty("CoreWebView2Controller", Flags)?.GetValue(web)
                is not CoreWebView2Controller controller) throw new InvalidOperationException("WebView2 controller missing");
            activeController = controller;
            controller.IsVisible = true;
            Viewer().CoreWebView2.IsMuted = true;
            var start = (Action)Field("_preparedMedia").GetValue(window)!;
            Field("_preparedMedia").SetValue(window, null);
            start();
            Invoke("StartMediaTimer");
        }

        async Task<CoreWebView2> PlayAsync(string file)
        {
            await Prepare(file);
            Check(View() == "VideoView" && Displayed() == file && Field("_webm").GetValue(window) is not null,
                $"WebM opens in VideoView, got {View()} {Element<TextBlock>("ErrorText").Text}");
            var core = Viewer().CoreWebView2;
            core.IsMuted = true;
            var start = Field("_preparedMedia").GetValue(window) as Action;
            Check(start is not null && !timer.IsEnabled, "Wait for Explorer confirmation before starting playback");
            await ExpectVideoAsync(core, "v.paused && v.currentTime === 0", "No early playback");
            StartHidden();
            await ExpectVideoAsync(core, @"!v.paused && v.currentTime > .1 && v.readyState >= 2 &&
                v.videoWidth === 96 && v.videoHeight === 64 && v.getVideoPlaybackQuality().totalVideoFrames > 0",
                "Decode a WebM frame and advance playback");
            return core;
        }

        try
        {
            foreach (var clip in new[] { vp8, vp9 })
            {
                var core = await PlayAsync(clip);
                for (int i = 0; i < 30 && position.Value == 0; i++) await Task.Delay(25);
                Check(timer.IsEnabled && position.Maximum is > 1.8 and < 2.2 && position.Value > 0,
                    "Decoded duration and position reach the WPF slider");
                Toggle();
                await ExpectVideoAsync(core, "v.paused", "Pause");
                Check(!timer.IsEnabled, "Pause stops position updates");
                position.Value = 1.2;
                await ExpectVideoAsync(core, "!v.seeking && Math.abs(v.currentTime - 1.2) < .15", "Seek while paused");
                if (clip == vp8) RenderLayout("webm", "VideoPlayPauseButton", "VideoPositionSlider",
                    "VideoTimeText", "VideoVolumeSlider", "VideoMuteButton");
                Invoke("MuteButton_Click", window, new RoutedEventArgs());
                await ExpectVideoAsync(core, "v.muted", "Mute");
                Invoke("MuteButton_Click", window, new RoutedEventArgs());
                await ExpectVideoAsync(core, "!v.muted", "Unmute silent fixture");
                volume.Value = .31;
                await ExpectVideoAsync(core, "Math.abs(v.volume - .31) < .001", "WPF volume reaches video");
                core.IsMuted = true;
                Toggle();
                await ExpectVideoAsync(core, "!v.paused && v.currentTime > 1.25", "Resume after seeking");
                if (clip == vp8)
                {
                    await ExpectVideoAsync(core, "v.paused && v.currentTime < .05", "End of clip resets to the first frame");
                    Check(!timer.IsEnabled, "End of clip stops the WPF playback timer");
                    Toggle();
                    await ExpectVideoAsync(core, "!v.paused && v.currentTime > .1", "Replay after ending");
                }
                HideController();
                await Prepare(text);
                Check(View() == "TextView" && Displayed() == text && !timer.IsEnabled &&
                    Field("_webm").GetValue(window) is null, "Switching away stops active WebM");
            }

            var recordingCore = await PlayAsync(recording);
            Toggle();
            await ExpectVideoAsync(recordingCore, "v.paused && v.buffered.length > 0", "Pause a recording");
            Check(position.IsEnabled && position.Maximum > .5, "A recording can seek within buffered footage");
            position.Value = .5;
            await ExpectVideoAsync(recordingCore, "!v.seeking && Math.abs(v.currentTime - .5) < .15",
                "Seek in a WebM without declared duration");
            HideController();
            await Prepare(broken);
            StartHidden();
            for (var i = 0; i < 80 && View() != "ErrorView"; i++) await Task.Delay(50);
            Check(View() == "ErrorView" && !timer.IsEnabled && Field("_preparedMedia").GetValue(window) is null,
                "Invalid WebM cannot start playback");
            HideController();
            var earlier = Prepare(vp8);
            await Task.Delay(12);
            var middle = Prepare(broken);
            await Task.Delay(12);
            await Task.WhenAll(earlier, middle, Prepare(vp9));
            await Task.Delay(250);
            Check(View() == "VideoView" && Displayed() == vp9 && !timer.IsEnabled,
                "Cancelled clip and stale error cannot replace the last selection");

            await PlayAsync(vp9);
            var old = Viewer();
            HideController();
            window.HidePreview();
            Check(!timer.IsEnabled && Field("_webm").GetValue(window) is null && Displayed() is null,
                "Hide clears media state");
            for (int i = 0; i < 80 && !(bool)Invoke("CanRetainBrowser")!; i++) await Task.Delay(50);
            Check((bool)Invoke("CanRetainBrowser")!, "Idle WebM controller is blank and suspended");
            Invoke("ReleaseIdleResources");
            Check(old.Parent is null && !ReferenceEquals(old, Viewer()), "Idle cleanup disposes the video viewer");
            await PlayAsync(vp9);
        }
        finally
        {
            HideController();
            window.HidePreview();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Invoke("ReleaseIdleResources");
            volume.Value = originalVolume;
        }
    }
}
