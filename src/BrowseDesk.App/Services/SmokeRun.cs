using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrowseDesk.App.Views;
using BrowseDesk.Core;
using Microsoft.Web.WebView2.Core;

namespace BrowseDesk.App.Services;

/// <summary>
/// The hidden test run (build\ui-smoke.ps1 starts BrowseDesk on a desktop of its own): plays a test tone in a page,
/// captures it while the tab is muted (as "only on the speakers" does), loads a test extension and uBlock Origin Lite,
/// takes screenshots and writes result.json. It never talks to MiniDesk Audio or the speakers.
/// </summary>
public sealed class SmokeRun(MainWindow window, string folder, AppPaths paths)
{
    public async Task RunAsync()
    {
        var result = new Dictionary<string, object?>();
        try
        {
            var tab = window.Current!;
            var site = WriteTestPage();

            // Muted for the whole run, so the test tone never reaches the speakers or headphones of this PC.
            tab.Core.IsMuted = true;

            // A file:// page counts as cross-origin for captureStream(); a virtual host is a normal origin.
            tab.Core.SetVirtualHostNameToFolderMapping("smoke.test", site, CoreWebView2HostResourceAccessKind.Allow);
            var loaded = new TaskCompletionSource<bool>();
            tab.Core.NavigationCompleted += (_, e) =>
            {
                if (tab.Core.Source.StartsWith("https://smoke.test/", StringComparison.Ordinal))
                {
                    loaded.TrySetResult(e.IsSuccess);
                }
            };
            tab.Navigate("https://smoke.test/index.html");
            result["pageLoaded"] = await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));

            for (var i = 0; i < 50 && !tab.Core.IsDocumentPlayingAudio; i++)
            {
                await Task.Delay(100);
            }

            result["pagePlaysAudio"] = tab.Core.IsDocumentPlayingAudio;

            // The tab is muted from the start (above): the capture must still get the full sound.
            using var capture = new TabCapture(tab.Core);
            var samples = new List<short>();
            capture.Pcm += pcm =>
            {
                for (var i = 0; i + 1 < pcm.Length; i += 2)
                {
                    samples.Add(BitConverter.ToInt16(pcm, i));
                }
            };
            var info = await capture.StartAsync();
            await Task.Delay(3000);
            await capture.StopAsync();

            var rms = samples.Count == 0 ? 0 : Math.Sqrt(samples.Average(sample => (double)sample * sample)) / short.MaxValue;
            result["captureSampleRate"] = info.SampleRate;
            result["captureTitle"] = info.Title;
            result["capturedSamples"] = samples.Count;
            result["captureRmsWhileMuted"] = Math.Round(rms, 4);

            // The page's own volume (YouTube's slider and loudness normalisation) must not make the stream softer.
            await tab.Core.ExecuteScriptAsync("document.getElementById('tone').volume = 0.25");
            samples.Clear();
            await capture.StartAsync();
            await Task.Delay(2000);
            await capture.StopAsync();
            var quietRms = samples.Count == 0 ? 0 : Math.Sqrt(samples.Average(sample => (double)sample * sample)) / short.MaxValue;
            result["captureRmsAtPageVolume25"] = Math.Round(quietRms, 4);
            var keepsLevel = quietRms > rms * 0.8;
            await tab.Core.ExecuteScriptAsync("document.getElementById('tone').volume = 1");

            // A new video in the same player (YouTube's next video): the element gets another source mid-capture.
            // Then the page swaps in a new element. The sound must keep coming without reconnecting.
            samples.Clear();
            await capture.StartAsync();
            await Task.Delay(1000);
            await tab.Core.ExecuteScriptAsync("(() => { const t = document.getElementById('tone'); t.src = 'tone2.wav'; t.play(); })()");
            await Task.Delay(3000);
            var afterNewSource = TailRms(samples);
            await tab.Core.ExecuteScriptAsync("""
                (() => {
                    document.getElementById('tone').remove();
                    const a = document.createElement('audio'); a.id = 'tone'; a.src = 'tone.wav'; a.loop = true;
                    document.body.append(a); a.play();
                })()
                """);
            await Task.Delay(3000);
            var afterNewElement = TailRms(samples);
            await capture.StopAsync();
            result["captureRmsAfterNewSource"] = Math.Round(afterNewSource, 4);
            result["captureRmsAfterNewElement"] = Math.Round(afterNewElement, 4);
            var followsChanges = afterNewSource > 0.05 && afterNewElement > 0.05;

            // A radio site: the player plays a station from another server without CORS, which can't be captured. The
            // capture hands over the URL instead (the speakers play it themselves) and reports pause and a new station.
            // A virtual host counts as same-origin for capture, so the "radio server" answers from here, without CORS.
            tab.Core.AddWebResourceRequestedFilter("https://other.test/*", CoreWebView2WebResourceContext.Media);
            tab.Core.WebResourceRequested += (_, e) =>
            {
                if (e.Request.Uri.StartsWith("https://other.test/", StringComparison.Ordinal))
                {
                    var file = Path.Combine(site, Path.GetFileName(new Uri(e.Request.Uri).AbsolutePath));
                    e.Response = tab.Core.Environment.CreateWebResourceResponse(new MemoryStream(File.ReadAllBytes(file)), 200, "OK", "Content-Type: audio/wav");
                }
            };
            loaded = new TaskCompletionSource<bool>();
            tab.Navigate("https://smoke.test/radio.html");
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(1500);
            var directEvents = new List<string>();
            capture.Direct += (url, paused, _, _) => directEvents.Add($"{url} {(paused ? "paused" : "playing")}");
            var radio = await capture.StartAsync();
            result["radioDirectUrl"] = radio.DirectUrl;
            await tab.Core.ExecuteScriptAsync("document.getElementById('radio').pause()");
            await Task.Delay(1500);
            await tab.Core.ExecuteScriptAsync("(() => { const r = document.getElementById('radio'); r.src = 'https://other.test/tone2.wav'; r.play(); })()");
            await Task.Delay(2000);
            await capture.StopAsync();
            result["radioEvents"] = directEvents.ToArray();
            // A player that is never put in the page (SomaFM: document.createElement('audio') + hls.js): the media
            // tracker remembers it, so it is captured like any other.
            loaded = new TaskCompletionSource<bool>();
            tab.Navigate("https://smoke.test/hidden.html");
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(1500);
            samples.Clear();
            await capture.StartAsync();
            await Task.Delay(2500);
            await capture.StopAsync();
            var hiddenRms = TailRms(samples);
            result["captureRmsHiddenPlayer"] = Math.Round(hiddenRms, 4);
            var findsHiddenPlayer = hiddenRms > 0.05;

            var playsRadioDirect = findsHiddenPlayer &&radio.DirectUrl == "https://other.test/tone.wav"
                && directEvents.Contains("https://other.test/tone.wav paused")
                && directEvents.Contains("https://other.test/tone2.wav playing");

            // "Block YouTube Mixes" (on by default): a Mix link opens without it, also when YouTube moves on inside the
            // page. A local page plays the part of www.youtube.com; nothing goes to the real YouTube.
            var youtube = Path.Combine(folder, "youtube");
            Directory.CreateDirectory(youtube);
            File.WriteAllText(Path.Combine(youtube, "watch.html"), "<!doctype html><title>Fake YouTube</title><p>watch</p>");
            tab.Core.SetVirtualHostNameToFolderMapping("www.youtube.com", youtube, CoreWebView2HostResourceAccessKind.Allow);
            tab.Navigate("https://www.youtube.com/watch.html?v=abc&list=RDabc&start_radio=1");
            await Task.Delay(2500);
            result["mixLinkOpenedAs"] = tab.Core.Source;
            await tab.Core.ExecuteScriptAsync("history.pushState({}, '', '/watch.html?v=def&list=RDdef&start_radio=1')");
            await Task.Delay(2500);
            result["mixInPageOpenedAs"] = tab.Core.Source;
            var blocksMixes = (string)result["mixLinkOpenedAs"]! == "https://www.youtube.com/watch.html?v=abc"
                && (string)result["mixInPageOpenedAs"]! == "https://www.youtube.com/watch.html?v=def";

            // "Keep YouTube playing" (on by default): the "Continue watching?" dialog (one button, over a paused video) is
            // answered; a real question with Cancel is left alone.
            File.WriteAllText(Path.Combine(youtube, "still.html"), """
                <!doctype html><title>Fake YouTube still watching</title>
                <style>yt-confirm-dialog-renderer, div { display: block; }</style>
                <video class="html5-main-video" muted></video>
                <yt-confirm-dialog-renderer id="still"><p>Video paused. Continue watching?</p>
                  <div id="confirm-button"><button onclick="window.answered = true">Yes</button></div></yt-confirm-dialog-renderer>
                <yt-confirm-dialog-renderer id="remove"><p>Remove from playlist?</p>
                  <div id="cancel-button"><button>Cancel</button></div>
                  <div id="confirm-button"><button onclick="window.wronglyAnswered = true">Remove</button></div></yt-confirm-dialog-renderer>
                """);
            tab.Navigate("https://www.youtube.com/still.html");
            await Task.Delay(3000);
            var keepPlaying = await tab.Core.ExecuteScriptAsync("JSON.stringify({ answered: window.answered === true, wronglyAnswered: window.wronglyAnswered === true, lactFresh: Date.now() - (window._lact ?? 0) < 10000 })");
            result["keepYouTubePlaying"] = keepPlaying;
            var answersStillWatching = keepPlaying.Contains("\\\"answered\\\":true") && keepPlaying.Contains("\\\"wronglyAnswered\\\":false") && keepPlaying.Contains("\\\"lactFresh\\\":true");
            tab.Core.ClearVirtualHostNameToFolderMapping("www.youtube.com");

            var profile = tab.Core.Profile;
            var test = await window.Extensions.AddFromPathAsync(profile, WriteTestExtension());
            result["testExtension"] = test.Name;

            var settings = new BrowserSettings();
            await window.Extensions.EnsureUBlockLiteAsync(profile, settings);
            var installed = await window.Extensions.ListAsync(profile);
            result["extensions"] = installed.Select(extension => $"{extension.Name} ({(extension.Extension.IsEnabled ? "on" : "off")})").ToArray();
            result["uBlockLite"] = installed.Any(extension => extension.Name.Contains("uBlock", StringComparison.OrdinalIgnoreCase));

            await Screenshot(tab.Core);

            // The visit to the test page is in the history, and the history window shows it.
            var visits = window.History.Search("smoke.test");
            result["historyVisits"] = visits.Select(visit => $"{visit.Title} ({visit.Url})").ToArray();
            var historyWindow = window.OpenHistory();
            await Task.Delay(800);
            SaveImage((FrameworkElement)historyWindow.Content, historyWindow, "history.png");
            historyWindow.Close();
            result["theme"] = ThemeService.IsDark ? "Dark" : "Light";
            result["windowIcon"] = window.Icon is BitmapSource icon ? $"{icon.PixelWidth} px" : null;

            result["ok"] = (bool)result["pageLoaded"]! && (bool)result["pagePlaysAudio"]! && rms > 0.02 && keepsLevel && followsChanges && playsRadioDirect && blocksMixes && answersStillWatching
                && installed.Any(extension => extension.Name == "BrowseDesk smoke test") && (bool)result["uBlockLite"]!
                && visits.Any(visit => visit.Title == "BrowseDesk smoke test") && result["windowIcon"] is not null;
        }
        catch (Exception exception)
        {
            result["ok"] = false;
            result["error"] = exception.ToString();
            paths.Write("Smoke run: " + exception);
        }

        await File.WriteAllTextAsync(Path.Combine(folder, "result.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Application.Current.Shutdown();
    }

    /// <summary>RMS (0..1) of the last second of captured stereo 48 kHz samples.</summary>
    private static double TailRms(List<short> samples)
    {
        var tail = samples.Skip(Math.Max(0, samples.Count - 96000)).ToList();
        return tail.Count == 0 ? 0 : Math.Sqrt(tail.Average(sample => (double)sample * sample)) / short.MaxValue;
    }

    /// <summary>A page that plays a 440 Hz tone in a loop (tone2.wav is 660 Hz, for a source change); returns its folder.</summary>
    private string WriteTestPage()
    {
        var site = Path.Combine(folder, "site");
        Directory.CreateDirectory(site);
        WriteTone(Path.Combine(site, "tone.wav"), 440);
        WriteTone(Path.Combine(site, "tone2.wav"), 660);

        var page = Path.Combine(site, "index.html");
        File.WriteAllText(page, """
            <!doctype html>
            <title>BrowseDesk smoke test</title>
            <h1>BrowseDesk smoke test</h1>
            <audio id="tone" src="tone.wav" loop autoplay controls></audio>
            <script>document.getElementById('tone').play();</script>
            """);
        File.WriteAllText(Path.Combine(site, "radio.html"), """
            <!doctype html>
            <title>BrowseDesk smoke radio</title>
            <h1>Radio</h1>
            <audio id="radio" src="https://other.test/tone.wav" loop autoplay controls></audio>
            <script>document.getElementById('radio').play();</script>
            """);
        File.WriteAllText(Path.Combine(site, "hidden.html"), """
            <!doctype html>
            <title>BrowseDesk smoke hidden player</title>
            <h1>A player outside the page</h1>
            <script>
                const player = document.createElement('audio');
                player.src = 'tone.wav';
                player.loop = true;
                player.play();
            </script>
            """);

        return site;
    }

    private static void WriteTone(string path, int frequency)
    {
        const int rate = 48000;
        using (var wav = new BinaryWriter(File.Create(path)))
        {
            const int samples = rate * 2;
            wav.Write("RIFF"u8);
            wav.Write(36 + samples * 2);
            wav.Write("WAVEfmt "u8);
            wav.Write(16);
            wav.Write((short)1);
            wav.Write((short)1);
            wav.Write(rate);
            wav.Write(rate * 2);
            wav.Write((short)2);
            wav.Write((short)16);
            wav.Write("data"u8);
            wav.Write(samples * 2);
            for (var i = 0; i < samples; i++)
            {
                wav.Write((short)(Math.Sin(2 * Math.PI * frequency * i / rate) * 12000));
            }
        }
    }

    private string WriteTestExtension()
    {
        var extension = Path.Combine(folder, "test-extension");
        Directory.CreateDirectory(extension);
        File.WriteAllText(Path.Combine(extension, "manifest.json"), """
            {
              "manifest_version": 3,
              "name": "BrowseDesk smoke test",
              "version": "1.0",
              "action": { "default_popup": "popup.html" }
            }
            """);
        File.WriteAllText(Path.Combine(extension, "popup.html"), "<!doctype html><p>Smoke test extension</p>");

        return extension;
    }

    private async Task Screenshot(CoreWebView2 core)
    {
        await using (var page = File.Create(Path.Combine(folder, "page.png")))
        {
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, page);
        }

        SaveImage((FrameworkElement)window.Content, window, "window.png");
    }

    /// <summary>Renders a window's content to a PNG (WebView2's own pixels are not included; see page.png for those).</summary>
    private void SaveImage(FrameworkElement content, Window owner, string name)
    {
        var dpi = VisualTreeHelper.GetDpi(owner);
        var bitmap = new RenderTargetBitmap((int)(content.ActualWidth * dpi.DpiScaleX), (int)(content.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var context = background.RenderOpen())
        {
            context.DrawRectangle(owner.Background, null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
        }

        bitmap.Render(background);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(folder, name));
        encoder.Save(file);
    }
}
