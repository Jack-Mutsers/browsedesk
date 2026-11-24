using BrowseDesk.Core;

namespace BrowseDesk.Tests;

public sealed class HistoryStoreTests : IDisposable
{
    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 24, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string path = Path.Combine(Path.GetTempPath(), $"browsedesk-history-{Guid.NewGuid():N}", "history.json");
    private readonly TestClock clock = new();

    public void Dispose()
    {
        if (Directory.Exists(Path.GetDirectoryName(path)))
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    private HistoryStore Store() => new(path, clock);

    [Fact]
    public void RecordsVisitsNewestFirstAndKeepsThemAcrossRestarts()
    {
        var store = Store();
        store.Visit("https://www.youtube.com/", "YouTube");
        clock.Now = clock.Now.AddMinutes(5);
        store.Visit("https://minidesk.test/", "MiniDesk");

        var reopened = Store().Search();
        Assert.Equal(["https://minidesk.test/", "https://www.youtube.com/"], reopened.Select(entry => entry.Url));
        Assert.Equal(clock.Now, reopened[0].VisitedAt);
    }

    [Fact]
    public void AReloadAddsNoSecondVisit()
    {
        var store = Store();
        store.Visit("https://www.youtube.com/", "");
        store.Visit("https://www.youtube.com/", "YouTube");

        var entry = Assert.Single(store.Search());
        Assert.Equal("YouTube", entry.Title);
    }

    [Fact]
    public void TakesThePageTitleWhenItArrives()
    {
        var store = Store();
        store.Visit("https://www.youtube.com/watch?v=abc", "https://www.youtube.com/watch?v=abc");
        store.UpdateTitle("https://www.youtube.com/watch?v=abc", "Lofi hip hop radio - YouTube");
        store.UpdateTitle("https://www.youtube.com/watch?v=abc", "   ");

        Assert.Equal("Lofi hip hop radio - YouTube", Store().Search()[0].Title);
    }

    [Fact]
    public void LeavesInternalPagesOut()
    {
        var store = Store();
        store.Visit("about:blank", "New tab");
        store.Visit("chrome-extension://abc/popup.html", "uBlock");

        Assert.Empty(store.Search());
    }

    [Fact]
    public void SearchesTitlesAndAddressesForEveryWord()
    {
        var store = Store();
        store.Visit("https://www.youtube.com/watch?v=1", "Lofi hip hop radio");
        clock.Now = clock.Now.AddMinutes(1);
        store.Visit("https://open.spotify.com/playlist/2", "Daily Mix 2");
        clock.Now = clock.Now.AddMinutes(1);
        store.Visit("https://www.youtube.com/watch?v=3", "Power metal mix");

        Assert.Equal(["https://www.youtube.com/watch?v=3", "https://www.youtube.com/watch?v=1"], store.Search("youtube").Select(entry => entry.Url));
        Assert.Equal(["https://www.youtube.com/watch?v=3"], store.Search("youtube MIX").Select(entry => entry.Url));
        Assert.Equal(3, store.Search("  ").Count);
    }

    [Fact]
    public void RemovesSelectedVisitsAndClearsByTime()
    {
        var store = Store();
        store.Visit("https://a.test/", "A");
        clock.Now = clock.Now.AddHours(2);
        store.Visit("https://b.test/", "B");
        clock.Now = clock.Now.AddMinutes(10);
        store.Visit("https://c.test/", "C");

        store.Remove([store.Search("b.test")[0]]);
        Assert.Equal(["https://c.test/", "https://a.test/"], store.Search().Select(entry => entry.Url));

        store.Clear(clock.Now.AddHours(-1));
        Assert.Equal(["https://a.test/"], Store().Search().Select(entry => entry.Url));

        store.Clear();
        Assert.Empty(Store().Search());
    }

    [Fact]
    public void KeepsAtMostTheLimit()
    {
        var store = new HistoryStore(path, clock, maxEntries: 10);
        for (var i = 0; i < 15; i++)
        {
            store.Visit($"https://site.test/{i}", $"Page {i}");
        }

        var all = store.Search();
        Assert.Equal(10, all.Count);
        Assert.Equal("https://site.test/14", all[0].Url);
        Assert.Equal("https://site.test/5", all[^1].Url);
    }

    [Fact]
    public void SurvivesADamagedFile()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ broken");

        var store = Store();
        Assert.Empty(store.Search());
        store.Visit("https://a.test/", "A");
        Assert.Single(Store().Search());
    }
}
