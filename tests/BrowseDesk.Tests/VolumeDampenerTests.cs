using BrowseDesk.Core;
using BrowseDesk.Core.MiniStream;

namespace BrowseDesk.Tests;

public class VolumeDampenerTests
{
    private readonly Dictionary<string, double> volumes = new() { ["one"] = 0.6, ["two"] = 0.35, ["quiet"] = 0.1 };
    private readonly Dictionary<string, double> before = [];
    private bool unreachable;
    private TaskCompletionSource? slow;

    private VolumeDampener Create() => new(before, speaker => Task.FromResult(volumes[speaker]), async (speaker, volume) =>
    {
        if (slow is not null)
        {
            await slow.Task;
        }

        if (unreachable)
        {
            throw new MiniDeskAudioException("Not reachable");
        }

        volumes[speaker] = volume;
    }, () => { });

    [Fact]
    public async Task GoesTo15PercentAndEachSpeakerBackToItsOwnVolume()
    {
        var dampener = Create();
        await dampener.SetAsync("one", true);
        await dampener.SetAsync("two", true);
        Assert.Equal((0.15, 0.15), (volumes["one"], volumes["two"]));

        await dampener.SetAsync("one", false);
        await dampener.SetAsync("two", false);
        Assert.Equal((0.6, 0.35), (volumes["one"], volumes["two"]));
        Assert.Empty(before);
    }

    [Fact]
    public async Task NeverMakesAQuietSpeakerLouder()
    {
        var dampener = Create();
        await dampener.SetAsync("quiet", true);
        Assert.Equal(0.1, volumes["quiet"]);
        Assert.True(dampener.IsDampened("quiet"));

        await dampener.SetAsync("quiet", false);
        Assert.Equal(0.1, volumes["quiet"]);
    }

    [Fact]
    public async Task ASecondClickDoesNotReplaceTheVolumeToGoBackTo()
    {
        var dampener = Create();
        slow = new TaskCompletionSource();
        var first = dampener.SetAsync("one", true);
        await dampener.SetAsync("one", false);
        slow.SetResult();
        await first;
        await dampener.SetAsync("one", true);

        Assert.Equal(0.6, before["one"]);
    }

    [Fact]
    public async Task AVolumeChosenInBetweenStays()
    {
        var dampener = Create();
        await dampener.SetAsync("one", true);
        volumes["one"] = 0.25;
        dampener.Forget("one");

        await dampener.SetAsync("one", false);
        Assert.Equal(0.25, volumes["one"]);
    }

    [Fact]
    public async Task AnUnreachableSpeakerKeepsItsVolumeToGoBackTo()
    {
        var dampener = Create();
        await dampener.SetAsync("one", true);
        unreachable = true;
        await Assert.ThrowsAsync<MiniDeskAudioException>(() => dampener.SetAsync("one", false));
        await Assert.ThrowsAsync<MiniDeskAudioException>(() => dampener.SetAsync("two", true));

        Assert.True(dampener.IsDampened("one"));
        Assert.False(dampener.IsDampened("two"));
    }

    [Fact]
    public async Task AllIsOnlyOnWhenEverySpeakerIs()
    {
        var dampener = Create();
        Assert.False(dampener.AllDampened([]));
        await dampener.SetAsync("one", true);
        Assert.False(dampener.AllDampened(["one", "two"]));
        await dampener.SetAsync("two", true);
        Assert.True(dampener.AllDampened(["one", "two"]));
    }

    [Fact]
    public void TheVolumesSurviveARestart()
    {
        var path = Path.Combine(Path.GetTempPath(), $"browsedesk-dampen-{Guid.NewGuid():N}.json");
        try
        {
            new BrowserSettings { VolumesBeforeDampening = { ["one"] = 0.6 } }.Save(path);
            Assert.Equal(0.6, BrowserSettings.Load(path).VolumesBeforeDampening["one"]);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
