using System.Text;
using BrowseDesk.Audio.Cast;
using BrowseDesk.Audio.Sonos;

namespace BrowseDesk.Audio.Tests;

public class SonosClientTests
{
    [Theory]
    [InlineData("http://192.168.5.6:47813/listen/ab.mp3", "x-rincon-mp3radio://192.168.5.6:47813/listen/ab.mp3")]
    [InlineData("https://stream.example/live?id=1&x=2", "x-rincon-mp3radio://https://stream.example/live?id=1&x=2")]
    public void WritesAStreamAsSonosWantsItAndBack(string web, string sonos)
    {
        Assert.Equal(sonos, SonosUri.FromWeb(web));
        Assert.Equal(web, SonosUri.ToWeb(sonos));
    }

    [Fact]
    public void OtherSourcesKeepTheirOwnAddress() => Assert.Equal("x-rincon-queue:RINCON_1#0", SonosUri.ToWeb("x-rincon-queue:RINCON_1#0"));

    [Fact]
    public void ReadsGroupsAndLeavesOutABoost()
    {
        const string state = """
            <ZoneGroupState><ZoneGroups>
              <ZoneGroup Coordinator="RINCON_B" ID="RINCON_B:1">
                <ZoneGroupMember UUID="RINCON_A" Location="http://192.168.5.1:1400/xml/device_description.xml" ZoneName="Kitchen &amp; Bar"/>
                <ZoneGroupMember UUID="RINCON_B" Location="http://192.168.5.2:1400/xml/device_description.xml" ZoneName="Living Room"/>
                <ZoneGroupMember UUID="RINCON_C" Location="http://192.168.5.3:1400/xml/device_description.xml" ZoneName="Living Room" Invisible="1"/>
              </ZoneGroup>
              <ZoneGroup Coordinator="RINCON_D" ID="RINCON_D:1">
                <ZoneGroupMember UUID="RINCON_D" Location="http://192.168.5.4:1400/xml/device_description.xml" ZoneName="BOOST" Invisible="1" IsZoneBridge="1"/>
              </ZoneGroup>
            </ZoneGroups><VanishedDevices/></ZoneGroupState>
            """;

        var group = Assert.Single(SonosClient.ParseGroups(state));

        Assert.Equal("192.168.5.2", group.Coordinator.Host);
        Assert.Equal(["RINCON_A", "RINCON_B"], group.VisibleIds);
        Assert.Equal("Kitchen & Bar", group.Members[0].Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not xml <")]
    [InlineData("<ZoneGroupState/>")]
    public void AnUnusableAnswerHasNoGroups(string? state) => Assert.Empty(SonosClient.ParseGroups(state));

    [Theory]
    [InlineData("Lofi Girl - Snowman", "Snowman", "Lofi Girl")]
    [InlineData("TYPE=SNG|TITLE Snowman|ARTIST Lofi Girl|ALBUM Winter", "Snowman", "Lofi Girl")]
    [InlineData("The news", "The news", null)]
    [InlineData("ZPSTR_BUFFERING", "Radio 1", null)]
    [InlineData("", "Radio 1", null)]
    public void ShowsTheSongOrElseTheStation(string streamContent, string title, string? artist)
    {
        var track = Metadata($"<r:streamContent>{streamContent}</r:streamContent><dc:title>live.mp3</dc:title>");

        Assert.Equal((title, artist), SonosClient.NowPlaying("x-rincon-mp3radio://stream.example/live.mp3", track, Metadata("<dc:title>Radio 1</dc:title>")));
    }

    [Fact]
    public void ShowsTitleAndArtistOfAMusicService() =>
        Assert.Equal(("Snowman", "Lofi Girl"), SonosClient.NowPlaying("x-sonos-spotify:track", Metadata("<dc:title>Snowman</dc:title><dc:creator>Lofi Girl</dc:creator>"), null));

    [Fact]
    public void OnlySpeakersCountInASearch()
    {
        Assert.True(SonosDiscovery.IsSpeaker(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nST: urn:schemas-upnp-org:device:ZonePlayer:1\r\nSERVER: Linux UPnP/1.0 Sonos/85.0 (ZPS17)\r\n\r\n")));
        Assert.False(SonosDiscovery.IsSpeaker(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nST: upnp:rootdevice\r\nSERVER: router\r\n\r\n")));
    }

    private static string Metadata(string item) =>
        $"""<DIDL-Lite xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:r="urn:schemas-rinconnetworks-com:metadata-1-0/" xmlns="urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/"><item>{item}</item></DIDL-Lite>""";
}

/// <summary>Sonos speakers behind the engine's own playback, next to Google speakers.</summary>
public sealed class SonosPlaybackTests : IDisposable
{
    private const string Station = "https://stream.example.com/538.mp3";
    private const string OtherStation = "http://stream.example.com/veronica.mp3";

    private readonly string folder = Path.Combine(Path.GetTempPath(), $"browsedesk-audio-test-{Guid.NewGuid():N}");
    private readonly FakeSonos sonos = new();
    private readonly FakeSpeakers google = new();
    private readonly StreamHub hub = new(new FakeAudioSystem());
    private readonly SpeakerSystems speakers;
    private readonly SpeakerPlayback playback;

    public SonosPlaybackTests()
    {
        sonos.Add("RINCON_A", "Kitchen", "10.0.0.1");
        sonos.Add("RINCON_B", "Living Room", "10.0.0.2");
        sonos.Add("RINCON_C", "Bedroom", "10.0.0.3");
        speakers = new SpeakerSystems(google, sonos.Speakers(Path.Combine(folder, "sonos.json"), "10.0.0.2"));
        speakers.ScanAsync(CancellationToken.None).GetAwaiter().GetResult();
        sonos.Commands.Clear();
        playback = new SpeakerPlayback(speakers, hub, new AudioEngineOptions { ControlPort = 1, StreamPort = 2, LanAddress = "10.0.0.9" });
    }

    public void Dispose()
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, true);
        }
    }

    private AudioStream Radio(string url = Station) => hub.StartDirect("Radio 538", url);

    private Task<IReadOnlyList<CastResult>> Cast(AudioStream stream, params string[] ids) => playback.CastAsync(stream, ids, CancellationToken.None);

    private string?[] Heard() => [sonos.Hears("RINCON_A"), sonos.Hears("RINCON_B"), sonos.Hears("RINCON_C")];

    private static void AllOk(IReadOnlyList<CastResult> results) => Assert.All(results, result => Assert.True(result.Ok, result.Message));

    [Fact]
    public async Task OneAnswerFindsTheWholeHouseholdAndItIsRemembered()
    {
        var found = speakers.List().Where(speaker => speaker.Brand == SpeakerBrand.Sonos).ToList();
        Assert.Equal(["Bedroom", "Kitchen", "Living Room"], found.Select(speaker => speaker.Name));
        Assert.Equal("Sonos Kitchen", found[1].Model);
        Assert.Equal(["mini-1", "mini-2"], speakers.List().Where(speaker => speaker.Brand == SpeakerBrand.Google).Select(speaker => speaker.Id).Order());

        // After a restart they are known without a search, and a scan asks them directly when nothing answers the search.
        var restarted = sonos.Speakers(Path.Combine(folder, "sonos.json"));
        Assert.Equal(3, restarted.List().Count);
        Assert.All(restarted.List(), speaker => Assert.Equal(SpeakerBrand.Sonos, speaker.Brand));
        sonos.Add("RINCON_D", "Office", "10.0.0.4");
        Assert.Equal(4, (await restarted.ScanAsync(CancellationToken.None)).Count);
    }

    [Fact]
    public async Task TheSecondHalfOfAStereoPairIsNoSpeakerOfItsOwn()
    {
        (sonos.Devices[2].Hidden, sonos.Devices[2].Coordinator) = (true, "RINCON_B");

        Assert.DoesNotContain(await speakers.ScanAsync(CancellationToken.None), speaker => speaker.Id == "RINCON_C");

        // The pair counts as one speaker: it is not taken apart.
        AllOk(await Cast(Radio(), "RINCON_B"));
        Assert.Equal([null, Station, Station], Heard());
    }

    [Fact]
    public async Task ASystemThatIsNotHereDoesNotHinderTheOther()
    {
        var onlySonos = new SpeakerSystems(
            new SpeakerService(new FakeCastDevice(), Path.Combine(folder, "speakers.json"), (_, _) => throw new CastException("No network")),
            sonos.Speakers(Path.Combine(folder, "sonos-2.json"), "10.0.0.1"));
        Assert.Equal(3, (await onlySonos.ScanAsync(CancellationToken.None)).Count);

        var onlyGoogle = new SpeakerSystems(new FakeSpeakers(), new FakeSonos().Speakers(Path.Combine(folder, "sonos-3.json")));
        Assert.Equal(["mini-1", "mini-2"], (await onlyGoogle.ScanAsync(CancellationToken.None)).Select(speaker => speaker.Id).Order());
    }

    [Fact]
    public async Task SpeakersPlayTogetherAsOneGroup()
    {
        var stream = Radio();

        AllOk(await Cast(stream, "RINCON_A", "RINCON_B"));

        Assert.Equal([Station, Station, null], Heard());
        Assert.Single(sonos.Commands, command => command.StartsWith("Play "));
        Assert.Equal(["RINCON_A", "RINCON_B"], stream.Speakers.Keys.Order());
        var status = await playback.StatusAsync("RINCON_B", CancellationToken.None);
        Assert.Equal((Station, "Radio 538", "Radio"), (status.MediaUrl, status.MediaTitle, status.AppName));
    }

    [Fact]
    public async Task GoogleAndSonosPlayTheSameStream()
    {
        var results = await Cast(Radio(), "mini-1", "RINCON_A", "mini-2");

        Assert.Equal(["mini-1", "RINCON_A", "mini-2"], results.Select(result => result.Id));
        AllOk(results);
        Assert.Equal((Station, Station), (sonos.Hears("RINCON_A"), google.Devices["mini-1"].ContentId));
    }

    [Fact]
    public async Task ASpeakerAddedLaterJoinsWithoutAnInterruption()
    {
        var stream = Radio();
        await Cast(stream, "RINCON_A");
        sonos.Commands.Clear();

        AllOk(await Cast(stream, "RINCON_A", "RINCON_C"));
        AllOk(await Cast(stream, "RINCON_B"));

        Assert.Equal([Station, Station, Station], Heard());
        Assert.DoesNotContain(sonos.Commands, command => command.StartsWith("Play "));
    }

    [Theory]
    [InlineData("RINCON_A")]
    [InlineData("RINCON_B")]
    public async Task StoppingOneLeavesTheOtherPlaying(string stopped)
    {
        var stream = Radio();
        await Cast(stream, "RINCON_A", "RINCON_B");

        await playback.StopAsync(stopped, CancellationToken.None);

        Assert.Null(sonos.Hears(stopped));
        var other = Assert.Single(stream.Speakers.Keys);
        Assert.Equal(Station, sonos.Hears(other));
        Assert.NotNull(hub.Find(stream.Id));
    }

    [Fact]
    public async Task AnotherStreamOnOneSpeakerLeavesTheOtherPlaying()
    {
        var first = Radio();
        await Cast(first, "RINCON_A", "RINCON_B");
        var second = Radio(OtherStation);

        AllOk(await Cast(second, "RINCON_A"));

        Assert.Equal([OtherStation, Station, null], Heard());
        Assert.Equal(["RINCON_B"], first.Speakers.Keys);
        Assert.Equal(["RINCON_A"], second.Speakers.Keys);
        await playback.StopAllAsync(first, CancellationToken.None);
        Assert.Equal([OtherStation, null, null], Heard());
    }

    [Fact]
    public async Task SpeakersGroupedInTheSonosAppThatWereNotChosenKeepTheirMusic()
    {
        (sonos.Devices[0].Uri, sonos.Devices[0].State) = ("x-rincon-queue:RINCON_A#0", "PLAYING");
        sonos.Devices[1].Coordinator = sonos.Devices[2].Coordinator = "RINCON_A";

        AllOk(await Cast(Radio(), "RINCON_A", "RINCON_C"));

        Assert.Equal([Station, "x-rincon-queue:RINCON_A#0", Station], Heard());
    }

    [Fact]
    public async Task DisconnectingStopsTheWholeGroupAndLeavesItTogether()
    {
        var stream = Radio();
        await Cast(stream, "RINCON_A", "RINCON_B");

        await playback.StopAllAsync(stream, CancellationToken.None);

        Assert.Equal([null, null, null], Heard());
        Assert.Equal(sonos.Devices[0].Coordinator, sonos.Devices[1].Coordinator);
    }

    [Fact]
    public async Task DisconnectingLeavesMusicStartedSinceInTheSonosApp()
    {
        var stream = Radio();
        await Cast(stream, "RINCON_A");
        sonos.Devices[0].Uri = "x-sonos-spotify:playlist";

        await playback.StopAllAsync(stream, CancellationToken.None);

        Assert.Equal("x-sonos-spotify:playlist", sonos.Hears("RINCON_A"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AStreamTheSpeakersCannotFetchSaysWhy(bool refuses)
    {
        (sonos.CannotFetch, sonos.StopsAtOnce) = (refuses, !refuses);

        var station = await Cast(Radio(), "RINCON_A", "RINCON_B");
        Assert.All(station, result => Assert.False(result.Ok));
        Assert.EndsWith("could not open this stream.", station[0].Message);

        var (tab, _) = hub.StartIngest("Tab", new NAudio.Wave.WaveFormat(48000, 16, 2));
        Assert.Contains("Windows Firewall", Assert.Single(await Cast(tab, "RINCON_A")).Message);
        Assert.Empty(tab.Speakers);
    }

    /// <summary>Sonos would play a tab's MP3 stream seconds late; a format it can't play as WAV still goes as MP3.</summary>
    [Theory]
    [InlineData(48000, "wav")]
    [InlineData(44100, "wav")]
    [InlineData(32000, "mp3")]
    public async Task ATabGoesToSonosAsWavAndToGoogleAsMp3(int sampleRate, string extension)
    {
        var (tab, _) = hub.StartIngest("Summer Vibes", new NAudio.Wave.WaveFormat(sampleRate, 16, 2));
        tab.Artist = "Dan Nigro";

        AllOk(await Cast(tab, "RINCON_A", "RINCON_B", "mini-1"));

        var url = $"http://10.0.0.9:2/listen/{tab.Token}.";
        Assert.Equal([url + extension, url + extension, null], Heard());
        Assert.Equal(url + "mp3", google.Devices["mini-1"].ContentId);
        Assert.Equal(extension == "wav", sonos.Devices[0].Uri.StartsWith("http:"));
        Assert.Contains("Summer Vibes", sonos.Devices[0].SourceMetadata);

        // One more joins without a break, and disconnecting knows its own stream again.
        sonos.Commands.Clear();
        AllOk(await Cast(tab, "RINCON_C"));
        Assert.DoesNotContain(sonos.Commands, command => command.StartsWith("Play "));
        await playback.StopAllAsync(tab, CancellationToken.None);
        Assert.Equal([null, null, null], Heard());
    }

    [Fact]
    public async Task AWavStreamThatReachedItsLengthIsPlayedAgain()
    {
        var (tab, _) = hub.StartIngest("Tab", new NAudio.Wave.WaveFormat(48000, 16, 2));
        await Cast(tab, "RINCON_A", "RINCON_B");
        sonos.Devices.ForEach(device => device.State = "STOPPED");

        await playback.PlayAgainAsync(tab);

        Assert.Equal(tab.UrlForSonos(new AudioEngineOptions { StreamPort = 2, LanAddress = "10.0.0.9" }), sonos.Hears("RINCON_B"));
    }

    [Fact]
    public async Task ASpeakerThatIsOffDoesNotKeepTheOthersSilent()
    {
        sonos.Devices[0].Off = true;

        var results = await Cast(Radio(), "RINCON_A", "RINCON_B");

        Assert.Equal((false, true), (results[0].Ok, results[1].Ok));
        Assert.Equal("Kitchen does not answer. Is it on, and on this network?", results[0].Message);
        Assert.Equal(Station, sonos.Hears("RINCON_B"));
    }

    [Fact]
    public async Task FollowsASpeakerToItsNewAddress()
    {
        sonos.Devices[0].Host = "10.0.0.77";

        await speakers.SetVolumeAsync("RINCON_A", 0.15, CancellationToken.None);
        await speakers.SetMutedAsync("RINCON_A", true, CancellationToken.None);

        var status = await speakers.StatusAsync("RINCON_A", CancellationToken.None);
        Assert.Equal((0.15, true, null), (status.Volume, status.Muted, status.AppName));
        Assert.Equal("10.0.0.77", speakers.List().Single(speaker => speaker.Id == "RINCON_A").Host);
        Assert.Equal(30, sonos.Devices[1].Volume);
    }

    [Fact]
    public async Task AStationThatPlaysOnIsKnownAfterARestart()
    {
        await Cast(Radio(), "RINCON_A", "RINCON_B");
        await playback.StopAsync("RINCON_B", CancellationToken.None);

        var newHub = new StreamHub(new FakeAudioSystem());
        var restarted = new SpeakerPlayback(speakers, newHub, new AudioEngineOptions { LanAddress = "10.0.0.9" });
        await restarted.RestoreAsync([new SavedDirectStream("Radio 538", Station, null, null, new() { ["RINCON_A"] = null, ["RINCON_B"] = null })]);

        Assert.Equal(["RINCON_A"], Assert.Single(newHub.Streams).Speakers.Keys);
    }
}
