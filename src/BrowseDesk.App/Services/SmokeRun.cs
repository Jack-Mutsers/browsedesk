using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrowseDesk.App.Views;
using BrowseDesk.Core;
using BrowseDesk.Core.Outputs;
using BrowseDesk.Core.Radio;
using Microsoft.Web.WebView2.Core;

namespace BrowseDesk.App.Services;

/// <summary>
/// The hidden test run (build\ui-smoke.ps1 starts BrowseDesk on a desktop of its own): plays a test tone in a page,
/// captures it while the tab is muted (as "only on the speakers" does), loads a test extension and uBlock Origin Lite,
/// takes screenshots and writes result.json. The audio engine runs on
/// this PC only: nothing searches for the speakers or talks to them.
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

            // The radio app: a station on a "radio server" of this PC (no CORS, like most stations, and with the song on
            // air in ICY metadata) plays through BrowseDesk's proxy in the hidden player. So it can be captured (not
            // direct), its song is known, and it keeps playing while the web browser is shown. The player is muted.
            var radioApp = await CheckRadioAppAsync(result);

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

            // "Skip YouTube repeats" (on by default): a 4000 s video whose tracklist covers the first half moves to its end
            // when playback reaches 2000 s. The player is a stand-in that only counts time; nothing plays.
            File.WriteAllText(Path.Combine(youtube, "watch.html"), """
                <!doctype html><title>Fake YouTube repeat</title>
                <div id="movie_player"><video class="html5-main-video" muted></video></div>
                <script>
                  const tracks = Array.from({ length: 10 }, (_, i) => `${Math.floor(i * 190 / 60)}:${String(i * 190 % 60).padStart(2, '0')} Song ${i}`);
                  const player = document.getElementById('movie_player');
                  player.getPlayerResponse = () => ({ videoDetails: { videoId: 'rep', shortDescription: 'Tracklist\n' + tracks.join('\n') } });
                  const video = player.querySelector('video');
                  let time = 1990;
                  Object.defineProperty(video, 'duration', { get: () => 4000 });
                  Object.defineProperty(video, 'paused', { get: () => false });
                  Object.defineProperty(video, 'currentTime', { get: () => time, set: value => { time = value; window.skippedTo = value; } });
                  setInterval(() => { if (time < 3999) time += 1; }, 400);
                </script>
                """);
            tab.Navigate("https://www.youtube.com/watch.html?v=rep");
            await Task.Delay(8000);
            var skipRepeats = await tab.Core.ExecuteScriptAsync("JSON.stringify({ repeatStart: window.__browseDeskRepeatStart ?? null, skippedTo: window.skippedTo ?? null })");
            result["skipYouTubeRepeats"] = skipRepeats;
            var skipsRepeats = skipRepeats.Contains("\\\"repeatStart\\\":2000") && skipRepeats.Contains("\\\"skippedTo\\\":4000");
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

            // Closing the last tab keeps the app open with a new tab on the start page.
            foreach (var open in window.OpenTabs.ToList())
            {
                await window.CloseTabAsync(open);
            }

            var lastTabReopens = window.IsLoaded && window.OpenTabs.Count == 1 && window.Current is not null;
            result["lastTabReopens"] = lastTabReopens;

            var dempen = await CheckDempenAsync(result);
            var engine = await CheckAudioEngineAsync(result);

            result["ok"] = (bool)result["pageLoaded"]! && (bool)result["pagePlaysAudio"]! && rms > 0.02 && keepsLevel && followsChanges && playsRadioDirect && radioApp && blocksMixes && answersStillWatching && skipsRepeats && lastTabReopens && dempen && engine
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

    /// <summary>
    /// The audio engine inside BrowseDesk: starts, sees the outputs of this PC, and turns a tab's sound into an MP3 stream
    /// (so its web server and MP3 encoder are in the build). It listens on 127.0.0.1 only and knows no speakers.
    /// </summary>
    private async Task<bool> CheckAudioEngineAsync(Dictionary<string, object?> result)
    {
        var engine = new BrowseDesk.Audio.AudioEngine(Path.Combine(folder, "audio"), onlyThisPc: true);
        var client = BrowseDesk.Core.MiniStream.AudioEngineClient.Create(engine.Address, engine.Key);
        var before = await client.IsRunningAsync();
        await engine.StartAsync();
        var speakers = await client.ScanAsync();
        var outputs = await client.OutputsAsync();

        var stream = await client.StartIngestAsync("Smoke", null, 48000, 2);
        using var http = new System.Net.Http.HttpClient();
        using var listening = await http.GetAsync(stream.Url, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
        await using var body = await listening.Content.ReadAsStreamAsync();
        await using (var ingest = await BrowseDesk.Core.MiniStream.IngestConnection.ConnectAsync(stream.IngestUrl!))
        {
            await ingest.SendPcmAsync(new byte[48000 * 4 / 2]);
            var start = new byte[2];
            await body.ReadExactlyAsync(start).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            result["engineMp3"] = start[0] == 0xFF && (start[1] & 0xE0) == 0xE0;
        }

        await engine.StopAsync();
        var after = await client.IsRunningAsync();
        result["audioEngine"] = $"before {before}, after {after}, speakers {speakers.Length}, outputs {outputs.Length}";
        return !before && !after && speakers.Length == 0 && (bool)result["engineMp3"]!;
    }

    /// <summary>Dempen with its real buttons, on speakers that only exist in memory.</summary>
    private async Task<bool> CheckDempenAsync(Dictionary<string, object?> result)
    {
        var fake = new SmokeSpeakers();
        var settings = new BrowserSettings();
        var panel = window.Outputs;
        panel.Initialize(settings, fake.CreateClient(), _ => window.Current?.Source, () => window.OpenTabs.Select(tab => tab.Source), () => { });
        await Task.Delay(1500);

        static void Click(System.Windows.Controls.Primitives.ButtonBase button) =>
            typeof(System.Windows.Controls.Primitives.ButtonBase).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(button, null);
        static IEnumerable<DependencyObject> Inside(DependencyObject parent) => Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(parent))
            .Select(index => VisualTreeHelper.GetChild(parent, index)).SelectMany(child => Inside(child).Prepend(child));
        var own = Inside(panel.Speakers).OfType<System.Windows.Controls.Primitives.ToggleButton>()
            .Where(button => button.Content as string == "Dempen").ToDictionary(button => ((SpeakerItem)button.DataContext).Id);

        var startsOff = panel.DampenAll is { IsEnabled: true, IsChecked: false } && !own["group"].IsVisible && own["one"].IsVisible;

        // One Mini on its own, then all: the one that is on already keeps the volume it goes back to.
        Click(own["one"]);
        await Task.Delay(500);
        var oneOnly = fake.Volumes is { } now && now["one"] == 0.15 && now["two"] == 0.4 && own["one"].IsChecked == true && panel.DampenAll.IsChecked == false;
        Click(panel.DampenAll);
        await Task.Delay(500);
        var all = fake.Volumes["one"] == 0.15 && fake.Volumes["two"] == 0.15 && own["two"].IsChecked == true && panel.DampenAll.IsChecked == true;
        SaveImage((FrameworkElement)window.Content, window, "dempen.png");
        Click(panel.DampenAll);
        await Task.Delay(500);
        var back = fake.Volumes["one"] == 0.62 && fake.Volumes["two"] == 0.4 && own["one"].IsChecked == false && panel.DampenAll.IsChecked == false
            && settings.VolumesBeforeDampening.Count == 0;
        SaveImage((FrameworkElement)window.Content, window, "dempen-off.png");

        // The percentage opens the quick volumes; picking one sets it (and ends Dempen for that Mini).
        Click(own["two"]);
        await Task.Delay(500);
        var percentage = Inside(panel.Speakers).OfType<System.Windows.Controls.Button>()
            .First(button => button.DataContext is SpeakerItem { Id: "two" } && button.Content is System.Windows.Controls.StackPanel);
        Click(percentage);
        await Task.Delay(500);
        var menu = percentage.ContextMenu;
        var choices = menu?.Items.OfType<System.Windows.Controls.MenuItem>().ToList() ?? [];
        var shows = menu?.IsOpen == true && choices.Select(choice => (string)choice.Header).SequenceEqual(OutputsPanel.QuickVolumes.Select(volume => $"{volume}%"))
            && choices.Single(choice => choice.IsChecked).Header as string == "15%";
        SaveImage((FrameworkElement)window.Content, window, "quick-volume.png");
        typeof(System.Windows.Controls.MenuItem).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(choices.Single(choice => (string)choice.Header == "30%"), null);
        menu!.IsOpen = false;
        await Task.Delay(500);
        var quick = shows && fake.Volumes["two"] == 0.3 && own["two"].IsChecked == false && settings.VolumesBeforeDampening.Count == 0;

        // Both systems are here: each has its own entry. Where only Sonos answers, only Sonos is offered and shown.
        string[] Types() => [.. panel.OutputType.Items.Cast<OutputTypeItem>().Select(type => type.Key)];
        string[] Rows() => [.. panel.Speakers.Items.Cast<SpeakerItem>().Select(item => item.Id).Order()];
        var both = Types().SequenceEqual([OutputTypes.Google, OutputTypes.Sonos, OutputTypes.ThisPc]) && Rows().SequenceEqual(["group", "one", "two"]);
        panel.ShowOutputType(OutputTypes.Sonos);
        both = both && Rows().SequenceEqual(["sonos"]);
        panel.ShowOutputType(OutputTypes.Google);
        fake.Away.UnionWith(["group", "one", "two"]);
        await Task.Delay(5000);
        var sonosOnly = Types().SequenceEqual([OutputTypes.Sonos, OutputTypes.ThisPc]) && Rows().SequenceEqual(["sonos"]) && settings.OutputsView == OutputTypes.Google;
        SaveImage((FrameworkElement)window.Content, window, "sonos-only.png");
        fake.Away.Clear();
        await Task.Delay(5000);
        var googleBack = panel.ShownType == OutputTypes.Google;
        result["speakerSystems"] = $"both {both}, sonosOnly {sonosOnly}, googleBack {googleBack}";

        result["dempen"] = $"startsOff {startsOff}, oneOnly {oneOnly}, all {all}, back {back}, quickVolume {quick}, set on {string.Join(' ', fake.VolumeSetOn)}";
        return both && sonosOnly && googleBack && startsOff && oneOnly && all && back && quick && !fake.VolumeSetOn.Contains("group");
    }

    private async Task<bool> CheckRadioAppAsync(Dictionary<string, object?> result)
    {
        using var station = new SmokeStation(WriteToneBytes(440, seconds: 40), "Smoke Artist - Smoke Song");

        window.SelectApp(AudioApps.Radio);
        await Task.Delay(500);
        result["radioAppShown"] = window.RadioView.IsVisible && !window.TabRow.IsVisible && !window.BrowserHost.IsVisible;
        result["radioOutputChoices"] = window.Outputs.LocalChoices.Items.Cast<LocalChoice>().Select(choice => choice.Id).ToArray();

        // The Outputs panel shows one type of output at a time, picked in its dropdown.
        var googleFirst = window.Outputs.SpeakerSection.IsVisible && !window.Outputs.LocalSection.IsVisible && window.Outputs.Scan.IsVisible && window.Outputs.NetworkButtons.IsVisible;
        window.Outputs.ShowOutputType(OutputTypes.ThisPc);
        await Task.Delay(300);
        result["outputTypeSwitches"] = googleFirst && window.Outputs.LocalSection.IsVisible && !window.Outputs.SpeakerSection.IsVisible
            && !window.Outputs.Scan.IsVisible && !window.Outputs.NetworkButtons.IsVisible && ((OutputTypeItem)window.Outputs.OutputType.SelectedItem).Key == OutputTypes.ThisPc;

        await window.RadioView.PlayAsync(new RadioStation("Smoke FM", station.Url, "NL", "test", "MP3", 128));
        for (var i = 0; i < 100 && !(window.Radio.IsPlaying && window.Radio.Song is not null); i++)
        {
            await Task.Delay(100);
        }

        result["radioPlayerPlays"] = window.Radio.IsPlaying;
        result["radioSong"] = window.Radio.Song;
        result["radioPlayerMuted"] = window.Radio.Tab?.Core.IsMuted;
        result["radioPlayerVisibility"] = await window.Radio.Tab!.Core.ExecuteScriptAsync("document.visibilityState");
        SaveImage((FrameworkElement)window.Content, window, "radio.png");

        // The menu bar is there in the radio app too (no address bar, so no ⋯ menu): its menus fill when they open.
        var menuItems = new List<string>();
        foreach (var menu in new[] { window.ViewMenu, window.YouTubeMenu, window.UpdatesMenu })
        {
            menu.IsSubmenuOpen = true;
            await Task.Delay(300);
            menuItems.Add($"{menu.Header}: {string.Join(", ", menu.Items.OfType<System.Windows.Controls.MenuItem>().Select(item => item.Header))}");
            menu.IsSubmenuOpen = false;
        }

        result["menuBar"] = menuItems.ToArray();
        result["menuBarShown"] = window.MenuBar.IsVisible;

        var samples = new List<short>();
        using var capture = new TabCapture(window.Radio.Tab!.Core);
        capture.Pcm += pcm =>
        {
            for (var i = 0; i + 1 < pcm.Length; i += 2)
            {
                samples.Add(BitConverter.ToInt16(pcm, i));
            }
        };
        var info = await capture.StartAsync();
        await Task.Delay(2000);
        var radioRms = TailRms(samples);

        // Back to the web browser: the radio plays on in its hidden player.
        window.SelectApp(AudioApps.Web);
        await Task.Delay(2500);
        var radioRmsBehindWeb = TailRms(samples);
        await capture.StopAsync();

        // To speakers (no device of this PC chosen) the station goes as its own URL, so they keep playing without BrowseDesk.
        var toSpeakers = await capture.StartAsync(preferDirect: true);
        await capture.StopAsync();
        result["radioAppDirectToSpeakers"] = toSpeakers.DirectUrl == station.Url;
        result["radioAppCaptured"] = info.DirectUrl is null;
        result["radioAppTitle"] = $"{info.Title} / {info.Artist}";
        result["radioAppCaptureRms"] = Math.Round(radioRms, 4);
        result["radioAppCaptureRmsBehindWeb"] = Math.Round(radioRmsBehindWeb, 4);
        result["webShownAgain"] = window.TabRow.IsVisible && !window.RadioView.IsVisible;

        window.SelectApp(AudioApps.Spotify);
        await Task.Delay(500);
        result["spotifyOutputChoices"] = window.Outputs.LocalChoices.Items.Cast<LocalChoice>().Select(choice => choice.Id).ToArray();
        SaveImage((FrameworkElement)window.Content, window, "spotify.png");
        window.SelectApp(AudioApps.Web);
        window.Radio.Stop();

        window.Outputs.ShowOutputType(OutputTypes.Google);

        // Every tab has its own outputs: the panel shows the selected tab's, and a new tab starts with the last used.
        var first = window.Current!;
        first.Outputs.Local = LocalTarget.Silent;
        var second = await window.NewTabAsync("about:blank");
        // ...except Silent here: a new tab sounds on this PC.
        var lastLocal = window.Settings.OutputsFor(AudioApps.Web).Local;
        var startsWithLastUsed = second.Outputs.Local == (lastLocal == LocalTarget.Silent ? LocalTarget.ThisPc : lastLocal);
        second.Outputs.Local = LocalTarget.ThisPc;
        window.Outputs.ShowOutputType(OutputTypes.ThisPc);
        string? Checked() => window.Outputs.LocalChoices.Items.Cast<LocalChoice>().FirstOrDefault(choice => choice.IsChecked)?.Id;
        window.Tabs.SelectedItem = first;
        await Task.Delay(300);
        var firstShows = Checked();
        window.Tabs.SelectedItem = second;
        await Task.Delay(300);
        var secondShows = Checked();
        window.Tabs.SelectedItem = first;
        await Task.Delay(300);
        result["tabOutputs"] = $"first {firstShows}, second {secondShows}, own source {first.Source != second.Source}, own outputs {first.Outputs != second.Outputs}";
        var tabOutputs = startsWithLastUsed && firstShows == LocalTarget.Silent && secondShows == LocalTarget.ThisPc && first.Source != second.Source && first.Outputs != second.Outputs
            && window.Outputs.Source == first.Source;

        // "Silent here" mutes a tab at once, also without speakers; This PC makes it sound again.
        second.Outputs.Local = LocalTarget.Silent;
        await second.Source!.SetLocalAsync(LocalTarget.Silent);
        var silentMutes = second.Core.IsMuted;
        second.Outputs.Local = LocalTarget.ThisPc;
        await second.Source.SetLocalAsync(LocalTarget.ThisPc);
        var thisPcUnmutes = !second.Core.IsMuted;
        result["silentHereMutesTab"] = silentMutes && thisPcUnmutes;
        tabOutputs = tabOutputs && silentMutes && thisPcUnmutes;
        await window.CloseTabAsync(second);
        window.Outputs.ShowOutputType(OutputTypes.Google);

        return tabOutputs && (bool)result["radioAppDirectToSpeakers"]! && (bool)result["radioAppShown"]! && (bool)result["webShownAgain"]! && (bool)result["outputTypeSwitches"]!
            && ((string[])result["radioOutputChoices"]!).SequenceEqual([LocalTarget.Silent, LocalTarget.ThisPc])
            && ((string[])result["spotifyOutputChoices"]!).SequenceEqual([LocalTarget.ThisPc])
            && window.Radio.Tab?.Core.IsMuted == true
            && (string?)result["radioPlayerVisibility"] == "\"visible\""
            && info.DirectUrl is null && radioRms > 0.05 && radioRmsBehindWeb > 0.05
            && (string?)result["radioSong"] == "Smoke Artist - Smoke Song"
            && window.MenuBar.IsVisible && menuItems.Count == 3 && menuItems.TrueForAll(line => !line.EndsWith(": "))
            && menuItems[1].Contains("Skip YouTube repeats") && menuItems[2].Contains("Check for updates");
    }

    /// <summary>
    /// A radio server on 127.0.0.1 for the smoke run: one WAV "stream" without a CORS header (as most stations), with the
    /// song on air every 8 KB in ICY metadata when the player asks for it.
    /// </summary>
    private sealed class SmokeStation : IDisposable
    {
        private const int MetaInterval = 8192;
        private readonly System.Net.Sockets.TcpListener listener = new(System.Net.IPAddress.Loopback, 0);
        private readonly byte[] audio;
        private readonly byte[] metadata;

        public SmokeStation(byte[] audio, string song)
        {
            this.audio = audio;
            var text = System.Text.Encoding.UTF8.GetBytes($"StreamTitle='{song}';");
            var blocks = (text.Length + 15) / 16;
            metadata = new byte[1 + (blocks * 16)];
            metadata[0] = (byte)blocks;
            text.CopyTo(metadata, 1);

            listener.Start();
            Url = $"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}/live";
            _ = ServeAsync();
        }

        public string Url { get; }

        public void Dispose() => listener.Stop();

        private async Task ServeAsync()
        {
            while (true)
            {
                System.Net.Sockets.TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync();
                }
                catch (Exception exception) when (exception is System.Net.Sockets.SocketException or ObjectDisposedException)
                {
                    return;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        try
                        {
                            var stream = client.GetStream();
                            var request = new StringBuilder();
                            var one = new byte[1];
                            while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one) == 1)
                            {
                                request.Append((char)one[0]);
                            }

                            var icy = request.ToString().Contains("Icy-MetaData: 1", StringComparison.OrdinalIgnoreCase);
                            var head = "HTTP/1.1 200 OK\r\nContent-Type: audio/wav\r\nConnection: close\r\n" + (icy ? $"icy-metaint: {MetaInterval}\r\n" : string.Empty) + "\r\n";
                            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head));
                            for (var offset = 0; offset < audio.Length; offset += MetaInterval)
                            {
                                await stream.WriteAsync(audio.AsMemory(offset, Math.Min(MetaInterval, audio.Length - offset)));
                                if (icy)
                                {
                                    await stream.WriteAsync(metadata);
                                }
                            }
                        }
                        catch (Exception exception) when (exception is IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
                        {
                        }
                    }
                });
            }
        }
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

    private static void WriteTone(string path, int frequency) => File.WriteAllBytes(path, WriteToneBytes(frequency, seconds: 2));

    private static byte[] WriteToneBytes(int frequency, int seconds)
    {
        const int rate = 48000;
        var bytes = new MemoryStream();
        using (var wav = new BinaryWriter(bytes))
        {
            var samples = rate * seconds;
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

        return bytes.ToArray();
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
