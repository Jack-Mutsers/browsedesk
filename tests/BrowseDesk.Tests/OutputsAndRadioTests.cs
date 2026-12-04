using System.Net;
using System.Text;
using BrowseDesk.Core;
using BrowseDesk.Core.MiniStream;
using BrowseDesk.Core.Outputs;
using BrowseDesk.Core.Radio;

namespace BrowseDesk.Tests;

internal sealed class FakeHttp(Func<HttpRequestMessage, string?, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.Method, request.RequestUri!.PathAndQuery, body));
        return answer(request, body);
    }
}

public class AppOutputsTests
{
    [Fact]
    public void TheWebBrowserStartsFromTheSettingsOfBeforeApps()
    {
        var settings = new BrowserSettings { SelectedSpeakers = ["mini-1"], OnlyOnSpeakers = true };

        var web = settings.OutputsFor(AudioApps.Web);

        Assert.Equal(["mini-1"], web.Speakers);
        Assert.Equal(LocalTarget.Silent, web.Local);
        Assert.Same(web, settings.OutputsFor(AudioApps.Web));
    }

    [Fact]
    public void OtherAppsPlayOnThisPcUntilSpeakersAreChosen()
    {
        var settings = new BrowserSettings { SelectedSpeakers = ["mini-1"] };

        var radio = settings.OutputsFor(AudioApps.Radio);

        Assert.Empty(radio.Speakers);
        Assert.Equal(LocalTarget.ThisPc, radio.Local);
    }

    [Fact]
    public void KeepsEachAppsOutputsAcrossASave()
    {
        var path = Path.Combine(Path.GetTempPath(), $"browsedesk-outputs-{Guid.NewGuid():N}.json");
        try
        {
            var settings = new BrowserSettings { SelectedApp = AudioApps.Spotify };
            settings.OutputsFor(AudioApps.Spotify).Local = "{0.0.0.00000000}.{bt}";
            settings.OutputsFor(AudioApps.Radio).Speakers.Add("mini-2");
            settings.RadioFavorites.Add(new RadioStation("SomaFM Groove Salad", "https://ice1.somafm.com/groovesalad-128-mp3", "US", "ambient", "MP3", 128));
            settings.Save(path);

            var loaded = BrowserSettings.Load(path);

            Assert.Equal(AudioApps.Spotify, loaded.SelectedApp);
            Assert.Equal("{0.0.0.00000000}.{bt}", loaded.OutputsFor(AudioApps.Spotify).Local);
            Assert.Equal(["mini-2"], loaded.OutputsFor(AudioApps.Radio).Speakers);
            Assert.Equal(settings.RadioFavorites, loaded.RadioFavorites);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ANewTabStartsWithACopyOfTheLastUsedOutputs()
    {
        var last = new AppOutputs { Speakers = ["mini-1"], Local = LocalTarget.Silent };

        var copy = last.Copy();
        copy.Speakers.Add("mini-2");
        copy.Local = LocalTarget.ThisPc;

        Assert.Equal(["mini-1"], last.Speakers);
        Assert.Equal(LocalTarget.Silent, last.Local);
    }

    [Fact]
    public void KeepsEachOpenTabsOutputs()
    {
        var path = Path.Combine(Path.GetTempPath(), $"browsedesk-tabs-{Guid.NewGuid():N}.json");
        try
        {
            var settings = new BrowserSettings
            {
                OpenTabs = ["https://a.test/", "https://b.test/"],
                OpenTabOutputs = [new AppOutputs { Speakers = ["mini-1"], Local = LocalTarget.Silent }, null],
            };
            settings.Save(path);

            var loaded = BrowserSettings.Load(path);

            Assert.Equal(["mini-1"], loaded.OpenTabOutputs[0]!.Speakers);
            Assert.Equal(LocalTarget.Silent, loaded.OpenTabOutputs[0]!.Local);
            Assert.Null(loaded.OpenTabOutputs[1]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(LocalTarget.Silent, false)]
    [InlineData(LocalTarget.ThisPc, false)]
    [InlineData("{0.0.0.00000000}.{bt}", true)]
    public void TellsADeviceFromTheOtherChoices(string? target, bool isDevice) => Assert.Equal(isDevice, LocalTarget.IsDevice(target));
}

public class RadioBrowserClientTests
{
    private static (RadioBrowserClient Client, FakeHttp Http) Create(Func<HttpRequestMessage, string?, HttpResponseMessage> answer)
    {
        var http = new FakeHttp(answer);
        return (new RadioBrowserClient(new HttpClient(http) { BaseAddress = new Uri(RadioBrowserClient.DefaultAddress) }), http);
    }

    [Fact]
    public async Task ReturnsPlayableStationsOnceEachMostVotedFirst()
    {
        var (client, http) = Create((_, _) => FakeHttp.Json("""
            [
              {"name":" Radio 538 ","url":"http://playlist/538.pls","url_resolved":"https://stream.538.nl/538_mp3","tags":"pop,hits,dutch,top40,dance","countrycode":"NL","codec":"MP3","bitrate":128,"hls":0},
              {"name":"Radio 538 copy","url":"https://stream.538.nl/538_mp3","url_resolved":"","tags":"","countrycode":"NL","codec":"mp3","bitrate":128,"hls":0},
              {"name":"HLS station","url":"https://x/live.m3u8","url_resolved":"https://x/live.m3u8","tags":"","countrycode":"NL","codec":"AAC","bitrate":96,"hls":1},
              {"name":"Unknown codec","url":"https://x/stream","url_resolved":"https://x/stream","tags":"","countrycode":"","codec":"UNKNOWN","bitrate":0,"hls":0},
              {"name":"Not a web address","url":"rtsp://x/stream","url_resolved":"rtsp://x/stream","tags":"","countrycode":"","codec":"MP3","bitrate":0,"hls":0},
              {"name":"Groove Salad","url":"https://ice1.somafm.com/groovesalad-128-aac","url_resolved":null,"tags":"ambient","countrycode":"US","codec":"AAC+","bitrate":128,"hls":0}
            ]
            """));

        var stations = await client.SearchAsync("538");

        Assert.Equal(
            [
                new RadioStation("Radio 538", "https://stream.538.nl/538_mp3", "NL", "pop, hits, dutch, top40", "MP3", 128),
                new RadioStation("Groove Salad", "https://ice1.somafm.com/groovesalad-128-aac", "US", "ambient", "AAC+", 128),
            ],
            stations);
        Assert.Equal("/json/stations/search?hidebroken=true&order=votes&reverse=true&limit=100&name=538", http.Requests.Single().Path);
    }

    [Fact]
    public async Task SearchesByGenreAndShowsTheMostPopularWithoutText()
    {
        var (client, http) = Create((_, _) => FakeHttp.Json("[]"));

        await client.SearchAsync("Lo Fi", byTag: true);
        await client.SearchAsync("  ");

        Assert.EndsWith("&tag=lo%20fi", http.Requests[0].Path);
        Assert.EndsWith("limit=100", http.Requests[1].Path);
    }

    [Fact]
    public async Task ReturnsAtMostFortyStations()
    {
        var entries = string.Join(',', Enumerable.Range(1, 60).Select(index => "{\"name\":\"S" + index + "\",\"url\":\"https://s/" + index + "\",\"codec\":\"MP3\",\"hls\":0}"));
        var (client, _) = Create((_, _) => FakeHttp.Json("[" + entries + "]"));

        Assert.Equal(40, (await client.SearchAsync("s")).Count);
    }

    [Fact]
    public async Task ExplainsWhenTheDirectoryFails()
    {
        var (client, _) = Create((_, _) => FakeHttp.Json("{}", HttpStatusCode.ServiceUnavailable));

        var error = await Assert.ThrowsAsync<RadioBrowserException>(() => client.SearchAsync("x"));

        Assert.Equal("The station directory answered with an error (503).", error.Message);
    }
}

public class IcyStreamTests
{
    private static byte[] Block(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var length = (bytes.Length + 15) / 16;
        var block = new byte[1 + (length * 16)];
        block[0] = (byte)length;
        bytes.CopyTo(block, 1);
        return block;
    }

    [Fact]
    public async Task ReturnsOnlyTheAudioAndReportsEachNewTitle()
    {
        var source = new MemoryStream([
            .. "abcd"u8.ToArray(), .. Block("StreamTitle='Röyksopp - Eple';StreamUrl='';"),
            .. "efgh"u8.ToArray(), 0,
            .. "ijkl"u8.ToArray(), .. Block("StreamTitle='Röyksopp - Eple';"),
            .. "mn"u8.ToArray(),
        ]);
        var titles = new List<string>();
        using var icy = new IcyStream(source, 4);
        icy.TitleChanged += titles.Add;

        var audio = new MemoryStream();
        await icy.CopyToAsync(audio, 3);

        Assert.Equal("abcdefghijklmn", Encoding.ASCII.GetString(audio.ToArray()));
        Assert.Equal(["Röyksopp - Eple"], titles);
    }

    [Theory]
    [InlineData("StreamTitle='';", null)]
    [InlineData("StreamUrl='x';", null)]
    [InlineData("StreamTitle='It's Over - Live';StreamUrl='';", "It's Over - Live")]
    public void ReadsTheTitleOfABlock(string text, string? title) => Assert.Equal(title is null ? null : title, IcyStream.ParseTitle(Encoding.UTF8.GetBytes(text)) is { Length: > 0 } found ? found : null);

    [Fact]
    public void ReadsLatin1Titles() => Assert.Equal("Beyoncé", IcyStream.ParseTitle(Encoding.Latin1.GetBytes("StreamTitle='Beyoncé';")));
}

public class MiniDeskAudioClientAppTests
{
    private static (MiniDeskAudioClient Client, FakeHttp Http) Create(Func<HttpRequestMessage, string?, HttpResponseMessage> answer)
    {
        var http = new FakeHttp(answer);
        return (new MiniDeskAudioClient(new HttpClient(http) { BaseAddress = new Uri(MiniDeskAudioClient.DefaultAddress) }), http);
    }

    [Fact]
    public async Task ReadsAppsAndOutputs()
    {
        var (client, _) = Create((request, _) => request.RequestUri!.AbsolutePath == "/apps"
            ? FakeHttp.Json("""[{"processId":200,"name":"Spotify","title":"Spotify Premium","playing":true,"outputId":null}]""")
            : FakeHttp.Json("""[{"id":"bt","name":"JBL Flip","isBluetooth":true,"connected":false,"isDefault":false}]"""));

        Assert.Equal(new AudioApp(200, "Spotify", "Spotify Premium", true, null), Assert.Single(await client.AppsAsync()));
        Assert.Equal(new AudioOutput("bt", "JBL Flip", true, false, false), Assert.Single(await client.OutputsAsync()));
    }

    [Fact]
    public async Task RoutesAnAppBackToTheDefaultWithAnExplicitNull()
    {
        var (client, http) = Create((_, _) => FakeHttp.Json("[]"));

        await client.RouteAppAsync(200, "bt");
        await client.RouteAppAsync(200, null);

        Assert.Equal(("/apps/200/route", """{"outputId":"bt"}"""), (http.Requests[0].Path, http.Requests[0].Body));
        Assert.Equal("""{"outputId":null}""", http.Requests[1].Body);
    }

    [Fact]
    public async Task StartsAnAppStreamAndPlaysAStreamOnThisPc()
    {
        const string Stream = """{"id":"s 1","name":"Spotify","url":"http://pc/listen/s1.mp3","listeners":0,"localOutputs":["bt"]}""";
        var (client, http) = Create((_, _) => FakeHttp.Json(Stream));

        var started = await client.StartAppStreamAsync(200);
        await client.ConnectOutputAsync("bt");
        await client.PlayLocalAsync("s 1", "bt");
        await client.StopLocalAsync("s 1", "bt");

        Assert.Equal(["bt"], started.LocalOutputs!);
        Assert.Equal(
            [
                (HttpMethod.Post, "/streams", """{"processId":200}"""),
                (HttpMethod.Post, "/outputs/connect", """{"outputId":"bt"}"""),
                (HttpMethod.Post, "/streams/s%201/local", """{"outputId":"bt"}"""),
                (HttpMethod.Delete, "/streams/s%201/local/bt", (string?)null),
            ],
            http.Requests);
    }
}

public class StationUrlTests
{
    [Theory]
    [InlineData("https://21223.live.streamtheworld.com/VERONICAAAC.aac", "https://playerservices.streamtheworld.com/api/livestream-redirect/VERONICAAAC.aac")]
    [InlineData("http://22593.live.streamtheworld.com:80/SKYRADIO.mp3?dist=web", "https://playerservices.streamtheworld.com/api/livestream-redirect/SKYRADIO.mp3")]
    [InlineData("https://icecast.omroep.nl/radio2-bb-mp3", "https://icecast.omroep.nl/radio2-bb-mp3")]
    [InlineData("https://playerservices.streamtheworld.com/api/livestream-redirect/QMUSIC.mp3", "https://playerservices.streamtheworld.com/api/livestream-redirect/QMUSIC.mp3")]
    public void StreamTheWorldServersBecomeTheRedirectAddress(string url, string expected) =>
        Assert.Equal(expected, BrowseDesk.Core.Radio.StationUrl.Stable(url));
}

public class SpeakerHandoverTests
{
    [Fact]
    public void WithoutReleasedSpeakersTheWholeStreamStops()
    {
        var handover = new BrowseDesk.Core.MiniStream.SpeakerHandover();
        handover.Add(["kantoor", "ontwerpers"]);

        Assert.True(handover.PlanStop().WholeStream);
    }

    [Fact]
    public void AnUntickedSpeakerPlaysOnAndOnlyTheTickedOnesStop()
    {
        var handover = new BrowseDesk.Core.MiniStream.SpeakerHandover();
        handover.Add(["kantoor", "ontwerpers"]);

        handover.Release("ontwerpers");
        var plan = handover.PlanStop();

        Assert.False(plan.WholeStream);
        Assert.Equal(["kantoor"], plan.Speakers);
        Assert.Equal(["kantoor"], handover.Controlled);
        // The released speaker stays with the old stream: the next stop is the whole (new) stream again.
        Assert.True(handover.PlanStop().WholeStream);
    }

    [Fact]
    public void TickingAReleasedSpeakerAgainControlsItAgain()
    {
        var handover = new BrowseDesk.Core.MiniStream.SpeakerHandover();
        handover.Add(["kantoor", "ontwerpers"]);
        handover.Release("ontwerpers");

        handover.Add(["ontwerpers"]);

        Assert.Equal(["kantoor", "ontwerpers"], handover.Controlled);
        Assert.True(handover.PlanStop().WholeStream);
    }

    [Fact]
    public void AForgottenSpeakerIsNeitherControlledNorReleased()
    {
        var handover = new BrowseDesk.Core.MiniStream.SpeakerHandover();
        handover.Add(["kantoor"]);
        handover.Release("kantoor");

        handover.Forget("kantoor");

        Assert.Empty(handover.Controlled);
        Assert.Empty(handover.Released);
    }
}
