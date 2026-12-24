using BrowseDesk.Audio.Cast;

namespace BrowseDesk.Audio.Tests;

/// <summary>Speakers that together are a Google group play through it, and changing one leaves the other playing.</summary>
public sealed class GroupPlaybackTests
{
    private const string Station = "https://stream.example.com/538.mp3";
    private const string OtherStation = "https://stream.example.com/veronica.mp3";

    private readonly FakeSpeakers speakers = new();
    private readonly StreamHub hub = new(new FakeAudioSystem());
    private readonly SpeakerPlayback playback;
    private readonly FakeCastDevice group;

    public GroupPlaybackTests()
    {
        // The fake multizone answer passes the ids through the real client, which strips the dashes.
        foreach (var (id, name) in new[] { ("one", "Ontwikkelaars"), ("two", "Ontwerpers"), ("three", "Keuken") })
        {
            speakers.Known[id] = new Speaker(id, name, "Google Nest Mini", "192.168.1.21", 8009);
            speakers.Devices[id] = new FakeCastDevice();
        }

        group = speakers.AddGroup("kantoor", "one", "two");
        playback = new SpeakerPlayback(speakers, hub, new AudioEngineOptions { ControlPort = 1, StreamPort = 2, LanAddress = "192.168.1.38" });
    }

    private FakeCastDevice One => speakers.Devices["one"];

    private FakeCastDevice Two => speakers.Devices["two"];

    private AudioStream Radio(string url = Station) => hub.StartDirect("Radio", url);

    private Task<IReadOnlyList<CastResult>> Cast(AudioStream stream, params string[] ids) => playback.CastAsync(stream, ids, CancellationToken.None);

    private static int Loads(FakeCastDevice device) => device.RequestTypes().Count(type => type == "LOAD");

    private static void Plays(string? url, FakeCastDevice device) => Assert.Equal(url, device.AppId is null ? null : device.ContentId);

    [Fact]
    public async Task AllMembersTogetherPlayThroughTheGroup()
    {
        var stream = Radio();

        var results = await Cast(stream, "one", "two", "three");

        Assert.Equal(["one", "two", "three"], results.Where(result => result.Ok).Select(result => result.Id));
        Plays(Station, group);
        Assert.Equal((0, 0, 1), (Loads(One), Loads(Two), Loads(speakers.Devices["three"])));
        Assert.Equal(["one", "three", "two"], stream.Speakers.Keys.Order());
    }

    [Fact]
    public async Task OneMemberPlaysByItself()
    {
        await Cast(Radio(), "one");

        Plays(Station, One);
        Assert.Equal(0, Loads(group));
    }

    [Fact]
    public async Task AddingTheSecondMemberMovesBothToTheGroup()
    {
        var stream = Radio();
        await Cast(stream, "one");

        await Cast(stream, "one", "two");

        Plays(Station, group);
        Plays(null, One);
        Assert.NotNull(hub.Find(stream.Id));
    }

    [Fact]
    public async Task StoppingOneLeavesTheOtherPlaying()
    {
        var stream = Radio();
        await Cast(stream, "one", "two");

        await playback.StopAsync("one", CancellationToken.None);

        Plays(null, group);
        Plays(null, One);
        Plays(Station, Two);
        Assert.Equal(["two"], stream.Speakers.Keys);

        await playback.StopAsync("two", CancellationToken.None);
        Plays(null, Two);
        Assert.Empty(hub.Streams);
    }

    [Fact]
    public async Task AnotherStationOnOneLeavesTheOtherOnTheFirst()
    {
        var first = Radio();
        var second = Radio(OtherStation);
        await Cast(first, "one", "two");

        await Cast(second, "one");

        Plays(null, group);
        Plays(OtherStation, One);
        Plays(Station, Two);

        // Stopping either one doesn't touch the other.
        await playback.StopAllAsync(first, CancellationToken.None);
        Plays(OtherStation, One);
        Plays(null, Two);
    }

    [Fact]
    public async Task BothBackOnOneStationPlayThroughTheGroupAgain()
    {
        var first = Radio();
        var second = Radio(OtherStation);
        await Cast(first, "one", "two");
        await Cast(second, "one");

        await Cast(second, "one", "two");

        Plays(OtherStation, group);
        Plays(null, One);
        Plays(null, Two);
        Assert.Equal([second], hub.Streams);
    }

    [Fact]
    public async Task ANewStationOnBothStaysInTheGroup()
    {
        var first = Radio();
        await Cast(first, "one", "two");
        var second = Radio(OtherStation);

        await Cast(second, "one", "two");

        Plays(OtherStation, group);
        Assert.Equal((0, 0), (Loads(One), Loads(Two)));
        Assert.Equal([second], hub.Streams);
    }

    [Fact]
    public async Task StoppingTheStreamStopsTheGroup()
    {
        var stream = Radio();
        await Cast(stream, "one", "two");

        await playback.StopAllAsync(stream, CancellationToken.None);

        Plays(null, group);
    }

    [Fact]
    public async Task AMemberShowsWhatTheGroupPlaysWithItsOwnVolume()
    {
        await Cast(Radio(), "one", "two");
        One.Volume = 0.7;

        var status = await playback.StatusAsync("one", CancellationToken.None);

        Assert.Equal((0.7, Station), (status.Volume, status.MediaUrl));
    }

    [Fact]
    public async Task SomethingSomeoneElseCastToAMemberIsLeftAlone()
    {
        await Cast(Radio(), "one", "two");
        (Two.AppId, Two.PlayerState, Two.ContentId) = ("spotify", "PLAYING", "spotify:track:1");

        await playback.StopAsync("one", CancellationToken.None);

        Assert.Equal(("spotify", "spotify:track:1"), (Two.AppId, Two.ContentId));
        Assert.Empty(hub.Streams);
    }

    [Fact]
    public async Task TheGroupChosenByNameCanBeTakenApartToo()
    {
        var first = Radio();
        await Cast(first, "kantoor");
        Plays(Station, group);

        await Cast(Radio(OtherStation), "one");

        Plays(null, group);
        Plays(OtherStation, One);
        Plays(Station, Two);
        Assert.Equal(["two"], first.Speakers.Keys);
    }

    [Fact]
    public async Task TheGroupAndItsMembersTogetherPlayOnce()
    {
        var results = await Cast(Radio(), "kantoor", "one", "two");

        Assert.All(results, result => Assert.True(result.Ok));
        Assert.Equal((1, 0, 0), (Loads(group), Loads(One), Loads(Two)));
    }

    [Fact]
    public async Task AGroupThatCannotBeReachedLeavesTheMembersPlayingByThemselves()
    {
        group.Unreachable = true;

        var results = await Cast(Radio(), "one", "two");

        Assert.All(results, result => Assert.True(result.Ok));
        Plays(Station, One);
        Plays(Station, Two);
    }
}
