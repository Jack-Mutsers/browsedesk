using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BrowseDesk.Audio.Tests;

public sealed class AudioEngineTests : IDisposable
{
    private const string Station = "https://radio.example/live.mp3";
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"browsedesk-audio-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task AnswersOnlyWithItsOwnKeyAndStopsAndStartsAgain()
    {
        var engine = new AudioEngine(folder, onlyThisPc: true);
        using var http = new HttpClient { BaseAddress = new Uri(engine.Address) };
        await engine.StartAsync();
        await engine.StartAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/status")).StatusCode);
        http.DefaultRequestHeaders.Add(AudioApi.Header, "1");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/status")).StatusCode);
        http.DefaultRequestHeaders.Remove(AudioApi.Header);
        http.DefaultRequestHeaders.Add(AudioApi.Header, engine.Key);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/status")).StatusCode);

        await engine.StopAsync();
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("/status"));
        await engine.StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/status")).StatusCode);
        await engine.StopAsync();
    }

    [Fact]
    public async Task AStationThatPlaysOnIsKnownAndCanBeStoppedAfterARestart()
    {
        var speakers = new FakeSpeakers();
        await speakers.ScanAsync(CancellationToken.None);
        await using (var first = await StartAsync(speakers))
        {
            await CastAsync(first, "mini-1", "mini-2");
            await first.StopAsync();
        }

        // Closing BrowseDesk leaves the station on; meanwhile someone casts something else to mini-2.
        Assert.Equal(Station, speakers.Devices["mini-1"].ContentId);
        speakers.Devices["mini-2"].ContentId = "https://elsewhere.example/music.mp3";

        await using var second = await StartAsync(speakers);
        var stream = Assert.Single(await StreamsAsync(second));
        Assert.Equal(["mini-1"], stream.GetProperty("speakers").EnumerateArray().Select(id => id.GetString()));

        await Client(second).PostAsync("/speakers/mini-1/stop", null);
        Assert.Null(speakers.Devices["mini-1"].AppId);
        await second.StopAsync();

        await using var third = await StartAsync(speakers);
        Assert.Empty(await StreamsAsync(third));
        await third.StopAsync();
    }

    [Fact]
    public async Task ADamagedFileIsNoReasonNotToStart()
    {
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "stations.json"), "{ not json");

        await using var app = await StartAsync(new FakeSpeakers());
        Assert.Empty(await StreamsAsync(app));
        await app.StopAsync();
    }

    private async Task<WebApplication> StartAsync(FakeSpeakers speakers)
    {
        var options = new AudioEngineOptions { ControlPort = 1, StreamPort = 2, LanAddress = "192.168.1.38", DirectStreamsPath = Path.Combine(folder, "stations.json") };
        var app = AudioApi.Build(options, new FakeAudioSystem(), speakers, builder => builder.WebHost.UseTestServer());
        await app.StartAsync();
        await app.Services.GetRequiredService<DirectStreamStore>().RestoreAsync();

        return app;
    }

    private static HttpClient Client(WebApplication app)
    {
        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add(AudioApi.Header, "1");

        return client;
    }

    private static async Task CastAsync(WebApplication app, params string[] speakerIds)
    {
        var client = Client(app);
        var stream = await (await client.PostAsJsonAsync("/streams/url", new { url = Station, name = "Radio" })).Content.ReadFromJsonAsync<JsonElement>();
        (await client.PostAsJsonAsync($"/streams/{stream.GetProperty("id").GetString()}/cast", new { speakerIds })).EnsureSuccessStatusCode();
    }

    private static async Task<List<JsonElement>> StreamsAsync(WebApplication app) =>
        [.. (await Client(app).GetFromJsonAsync<JsonElement>("/status")).GetProperty("streams").EnumerateArray()];
}
