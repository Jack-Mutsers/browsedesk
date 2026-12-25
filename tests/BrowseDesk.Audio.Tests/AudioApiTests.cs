using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace BrowseDesk.Audio.Tests;

public sealed class AudioApiTests : IAsyncLifetime
{
    private readonly FakeAudioSystem audio = new();
    private readonly FakeSpeakers speakers = new();
    private WebApplication app = null!;
    private HttpClient client = null!;

    public async Task InitializeAsync()
    {
        var options = new AudioEngineOptions { ControlPort = 1, StreamPort = 2, LanAddress = "192.168.1.38" };
        app = AudioApi.Build(options, audio, speakers, builder => builder.WebHost.UseTestServer());
        await app.StartAsync();
        client = app.GetTestClient();
        client.DefaultRequestHeaders.Add(AudioApi.Header, "1");
    }

    public async Task DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }

    [Fact]
    public async Task RefusesCallersWithoutTheHeader()
    {
        using var stranger = app.GetTestClient();

        var response = await stranger.GetAsync("/apps");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ListsAppsAndOutputs()
    {
        var apps = await client.GetFromJsonAsync<JsonElement>("/apps");
        var outputs = await client.GetFromJsonAsync<JsonElement>("/outputs");

        Assert.Equal("Firefox", apps[0].GetProperty("name").GetString());
        Assert.True(apps[0].GetProperty("playing").GetBoolean());
        Assert.True(outputs[1].GetProperty("isBluetooth").GetBoolean());
        Assert.False(outputs[1].GetProperty("connected").GetBoolean());
    }

    [Fact]
    public async Task RoutesAnAppAndBackToTheDefault()
    {
        (await client.PostAsJsonAsync("/apps/100/route", new { outputId = "{0.0.0.00000000}.{mini}" })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/apps/100/route", new { outputId = (string?)null })).EnsureSuccessStatusCode();

        Assert.Equal([(100, "{0.0.0.00000000}.{mini}"), (100, (string?)null)], audio.Routes);
    }

    [Fact]
    public async Task ConnectsBluetoothSpeakersOnly()
    {
        (await client.PostAsJsonAsync("/outputs/connect", new { outputId = "{0.0.0.00000000}.{mini}" })).EnsureSuccessStatusCode();
        var refused = await client.PostAsJsonAsync("/outputs/connect", new { outputId = "{0.0.0.00000000}.{speakers}" });

        Assert.Equal(["{0.0.0.00000000}.{mini}"], audio.Connected);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Equal("This output is not a Bluetooth speaker.", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
    }

    /// <summary>
    /// Runs on real Kestrel (loopback only, free ports): the test server ends long-running responses early,
    /// and only real sockets show the port split between the control API and the streams.
    /// </summary>
    [Fact]
    public async Task StreamsAnAppAsMp3OnTheStreamPortOnly()
    {
        var options = new AudioEngineOptions { ControlPort = FreePort(), StreamPort = FreePort(), StreamHost = "127.0.0.1", LanAddress = "127.0.0.1" };
        var kestrelAudio = new FakeAudioSystem();
        await using var kestrel = AudioApi.Build(options, kestrelAudio, new FakeSpeakers());
        await kestrel.StartAsync();

        using var control = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{options.ControlPort}") };
        control.DefaultRequestHeaders.Add(AudioApi.Header, "1");
        var started = await (await control.PostAsJsonAsync("/streams", new { processId = 100 })).Content.ReadFromJsonAsync<JsonElement>();
        var url = started.GetProperty("url").GetString()!;
        Assert.StartsWith($"http://127.0.0.1:{options.StreamPort}/listen/", url);

        using var speaker = new HttpClient();
        var response = await speaker.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("audio/mpeg", response.Content.Headers.ContentType?.MediaType);

        await using var body = await response.Content.ReadAsStreamAsync();
        await kestrelAudio.Capture.Writer.WriteAsync([0xFF, 0xFB, 0x90]);
        var buffer = new byte[3];
        await body.ReadExactlyAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new byte[] { 0xFF, 0xFB, 0x90 }, buffer);

        using var fromLan = new HttpClient();
        fromLan.DefaultRequestHeaders.Add(AudioApi.Header, "1");
        Assert.Equal(HttpStatusCode.Forbidden, (await fromLan.GetAsync($"http://127.0.0.1:{options.StreamPort}/apps")).StatusCode);

        var id = started.GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await control.DeleteAsync($"/streams/{id}")).StatusCode);
        await kestrel.StopAsync();
    }

    [Fact]
    public async Task EncodesABrowserTabSentOverTheIngestSocket()
    {
        var options = new AudioEngineOptions { ControlPort = FreePort(), StreamPort = FreePort(), StreamHost = "127.0.0.1", LanAddress = "127.0.0.1" };
        await using var kestrel = AudioApi.Build(options, new FakeAudioSystem(), new FakeSpeakers());
        await kestrel.StartAsync();

        using var control = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{options.ControlPort}") };
        control.DefaultRequestHeaders.Add(AudioApi.Header, "1");
        var started = await (await control.PostAsJsonAsync("/ingest", new { name = "Lofi - YouTube", sampleRate = 48000, channels = 2 })).Content.ReadFromJsonAsync<JsonElement>();
        var ingestUrl = started.GetProperty("ingestUrl").GetString()!;
        Assert.StartsWith($"ws://127.0.0.1:{options.ControlPort}/ingest/", ingestUrl);
        Assert.Equal(0, started.GetProperty("processId").GetInt32());

        using var speaker = new HttpClient();
        var response = await speaker.GetAsync(started.GetProperty("url").GetString(), HttpCompletionOption.ResponseHeadersRead);
        await using var body = await response.Content.ReadAsStreamAsync();

        using var tab = new System.Net.WebSockets.ClientWebSocket();
        await tab.ConnectAsync(new Uri(ingestUrl), CancellationToken.None);
        var tone = new byte[48000 * 4 / 10];
        for (var i = 0; i < tone.Length / 2; i++)
        {
            BitConverter.TryWriteBytes(tone.AsSpan(i * 2), (short)(Math.Sin(i * 0.05) * 8000));
        }

        // An odd split, so the encoder has to join sample frames across messages.
        await tab.SendAsync(tone.AsMemory(0, 1001), System.Net.WebSockets.WebSocketMessageType.Binary, true, CancellationToken.None);
        await tab.SendAsync(tone.AsMemory(1001), System.Net.WebSockets.WebSocketMessageType.Binary, true, CancellationToken.None);

        var header = new byte[2];
        await body.ReadExactlyAsync(header).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0xFF, header[0]);
        Assert.Equal(0xE0, header[1] & 0xE0);

        await tab.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "tab closed", CancellationToken.None);
        for (var i = 0; i < 50 && (await control.GetFromJsonAsync<JsonElement>("/status")).GetProperty("streams").GetArrayLength() > 0; i++)
        {
            await Task.Delay(50);
        }

        Assert.Equal(0, (await control.GetFromJsonAsync<JsonElement>("/status")).GetProperty("streams").GetArrayLength());
        await kestrel.StopAsync();
    }

    [Fact]
    public async Task SendsABrowserTabAsWav()
    {
        var options = new AudioEngineOptions { ControlPort = FreePort(), StreamPort = FreePort(), StreamHost = "127.0.0.1", LanAddress = "127.0.0.1", WavLength = 96000 };
        await using var kestrel = AudioApi.Build(options, new FakeAudioSystem(), new FakeSpeakers());
        await kestrel.StartAsync();
        var hub = kestrel.Services.GetRequiredService<StreamHub>();
        var (stream, encoder) = hub.StartIngest("Tab", new NAudio.Wave.WaveFormat(48000, 16, 2));
        using var speaker = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var url = stream.UrlForSonos(options);

        // Ends by itself at the length it said; the encoder fills in silence as long as the tab sends nothing.
        var whole = await speaker.GetAsync(url);
        var wav = await whole.Content.ReadAsByteArrayAsync();
        Assert.Equal("audio/wav", whole.Content.Headers.ContentType?.MediaType);
        Assert.Equal(44 + 96000, wav.Length);
        using (var reader = new NAudio.Wave.WaveFileReader(new MemoryStream(wav)))
        {
            Assert.Equal((48000, 16, 2, 96000L), (reader.WaveFormat.SampleRate, reader.WaveFormat.BitsPerSample, reader.WaveFormat.Channels, reader.Length));
        }

        // First the reserve that keeps a speaker from stuttering.
        Assert.All(wav.Skip(44).Take((int)(WavStream.Reserve.TotalSeconds * 192000)), value => Assert.Equal(0, value));

        // Goes on from halfway, in whole sample frames (one byte into a frame: three to fill it up).
        using var partly = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = new(44 + 48001, null) } };
        var rest = await speaker.SendAsync(partly);
        Assert.Equal((HttpStatusCode.PartialContent, 47999), (rest.StatusCode, (await rest.Content.ReadAsByteArrayAsync()).Length));

        using var beyond = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Range = new(44 + 96000, null) } };
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, (await speaker.SendAsync(beyond)).StatusCode);
        Assert.Equal(0, stream.Listeners);

        var app = hub.Start(100, "Spotify");
        Assert.Equal(HttpStatusCode.NotFound, (await speaker.GetAsync($"http://127.0.0.1:{options.StreamPort}/listen/{app.Token}.wav")).StatusCode);
        Assert.EndsWith(".mp3", app.UrlForSonos(options));
        encoder.Complete();
        await kestrel.StopAsync();
    }

    [Fact]
    public async Task FollowsWhatTheTabSaysIsPlaying()
    {
        var options = new AudioEngineOptions { ControlPort = FreePort(), StreamPort = FreePort(), StreamHost = "127.0.0.1", LanAddress = "127.0.0.1" };
        var kestrelSpeakers = new FakeSpeakers();
        await using var kestrel = AudioApi.Build(options, new FakeAudioSystem(), kestrelSpeakers);
        await kestrel.StartAsync();

        using var control = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{options.ControlPort}") };
        control.DefaultRequestHeaders.Add(AudioApi.Header, "1");
        var started = await (await control.PostAsJsonAsync("/ingest", new { name = "Lofi hip hop radio", artist = "Lofi Girl", sampleRate = 48000, channels = 2 })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Lofi Girl", started.GetProperty("artist").GetString());

        await control.PostAsJsonAsync($"/streams/{started.GetProperty("id").GetString()}/cast", new { speakerIds = new[] { "mini-1" } });
        var load = kestrelSpeakers.Devices["mini-1"].Received.Single(message => message.Type == "LOAD").Data()["media"]!["metadata"]!;
        Assert.Equal("Lofi Girl", load["artist"]!.GetValue<string>());

        using var tab = new System.Net.WebSockets.ClientWebSocket();
        await tab.ConnectAsync(new Uri(started.GetProperty("ingestUrl").GetString()!), CancellationToken.None);
        await tab.SendAsync("{\"title\":\"Next song\",\"artist\":\"Chillhop Music\"}"u8.ToArray(), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);
        await tab.SendAsync("not json"u8.ToArray(), System.Net.WebSockets.WebSocketMessageType.Text, true, CancellationToken.None);

        JsonElement stream = default;
        for (var i = 0; i < 50; i++)
        {
            stream = (await control.GetFromJsonAsync<JsonElement>("/status")).GetProperty("streams")[0];
            if (stream.GetProperty("title").GetString() == "Next song")
            {
                break;
            }

            await Task.Delay(20);
        }

        Assert.Equal("Next song", stream.GetProperty("title").GetString());
        Assert.Equal("Chillhop Music", stream.GetProperty("artist").GetString());
        await kestrel.StopAsync();
    }

    [Fact]
    public async Task RefusesIngestWithAnUnknownToken()
    {
        var options = new AudioEngineOptions { ControlPort = FreePort(), StreamPort = FreePort(), StreamHost = "127.0.0.1", LanAddress = "127.0.0.1" };
        await using var kestrel = AudioApi.Build(options, new FakeAudioSystem(), new FakeSpeakers());
        await kestrel.StartAsync();

        using var tab = new System.Net.WebSockets.ClientWebSocket();
        await Assert.ThrowsAsync<System.Net.WebSockets.WebSocketException>(() => tab.ConnectAsync(new Uri($"ws://127.0.0.1:{options.ControlPort}/ingest/wrong"), CancellationToken.None));
        await kestrel.StopAsync();
    }

    [Fact]
    public async Task ScansForSpeakers()
    {
        Assert.Equal(1, (await client.GetFromJsonAsync<JsonElement>("/speakers")).GetArrayLength());

        var found = await (await client.PostAsync("/speakers/scan", null)).Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(["Ontwerpers", "Ontwikkelaars"], found.EnumerateArray().Select(speaker => speaker.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task ControlsTheVolumeOfASpeaker()
    {
        var status = await (await client.PostAsJsonAsync("/speakers/mini-1/volume", new { level = 0.45 })).Content.ReadFromJsonAsync<JsonElement>();
        await client.PostAsJsonAsync("/speakers/mini-1/volume", new { muted = true });

        Assert.Equal(0.45, status.GetProperty("volume").GetDouble());
        Assert.Equal(0.45, speakers.Devices["mini-1"].Volume);
        Assert.True(speakers.Devices["mini-1"].Muted);
    }

    [Fact]
    public async Task CastsATabStreamToSeveralSpeakersAndEndsItWhenTheLastDisconnects()
    {
        await client.PostAsync("/speakers/scan", null);
        var started = await (await client.PostAsJsonAsync("/ingest", new { name = "Lofi", sampleRate = 48000, channels = 2 })).Content.ReadFromJsonAsync<JsonElement>();
        var id = started.GetProperty("id").GetString();

        var cast = await (await client.PostAsJsonAsync($"/streams/{id}/cast", new { speakerIds = new[] { "mini-1", "mini-2", "gone" } })).Content.ReadFromJsonAsync<JsonElement>();

        var results = cast.GetProperty("results").EnumerateArray().ToDictionary(result => result.GetProperty("id").GetString()!, result => result.GetProperty("ok").GetBoolean());
        Assert.Equal(new Dictionary<string, bool> { ["mini-1"] = true, ["mini-2"] = true, ["gone"] = false }, results);
        Assert.Equal(speakers.Devices["mini-1"].ContentId, started.GetProperty("url").GetString());
        Assert.Equal(id, (await client.GetFromJsonAsync<JsonElement>("/speakers"))[1].GetProperty("streamId").GetString());

        await client.PostAsync("/speakers/mini-1/stop", null);
        Assert.Single((await client.GetFromJsonAsync<JsonElement>("/status")).GetProperty("streams").EnumerateArray());
        Assert.Null(speakers.Devices["mini-1"].AppId);

        await client.PostAsync("/speakers/mini-2/stop", null);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>("/status")).GetProperty("streams").EnumerateArray());
    }

    [Fact]
    public async Task ASpeakerTakenByAnotherStreamIsNoLongerStoppedWithTheFirst()
    {
        await client.PostAsync("/speakers/scan", null);
        var first = (await (await client.PostAsJsonAsync("/ingest", new { name = "Tab one", sampleRate = 48000, channels = 2 })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        var second = (await (await client.PostAsJsonAsync("/ingest", new { name = "Tab two", sampleRate = 48000, channels = 2 })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        await client.PostAsJsonAsync($"/streams/{first}/cast", new { speakerIds = new[] { "mini-1", "mini-2" } });

        await client.PostAsJsonAsync($"/streams/{second}/cast", new { speakerIds = new[] { "mini-1" } });
        await client.DeleteAsync($"/streams/{first}");

        // mini-1 plays the second stream on; only mini-2 was stopped with the first.
        Assert.NotNull(speakers.Devices["mini-1"].AppId);
        Assert.Null(speakers.Devices["mini-2"].AppId);
        Assert.Equal(second, Assert.Single((await client.GetFromJsonAsync<JsonElement>("/status")).GetProperty("streams").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task AStreamWhoseLastSpeakerIsTakenEnds()
    {
        await client.PostAsync("/speakers/scan", null);
        var first = (await (await client.PostAsJsonAsync("/ingest", new { name = "Tab one", sampleRate = 48000, channels = 2 })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        var second = (await (await client.PostAsJsonAsync("/ingest", new { name = "Tab two", sampleRate = 48000, channels = 2 })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        await client.PostAsJsonAsync($"/streams/{first}/cast", new { speakerIds = new[] { "mini-1" } });

        await client.PostAsJsonAsync($"/streams/{second}/cast", new { speakerIds = new[] { "mini-1" } });

        Assert.Equal(second, Assert.Single((await client.GetFromJsonAsync<JsonElement>("/status")).GetProperty("streams").EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task CastsADirectStreamThatTheSpeakerFetchesItself()
    {
        await client.PostAsync("/speakers/scan", null);
        const string station = "https://stream.example.com/538NONSTOP.aac?dist=browsedesk";
        var started = await (await client.PostAsJsonAsync("/streams/url", new { url = station, name = "538 Non-Stop" })).Content.ReadFromJsonAsync<JsonElement>();
        var id = started.GetProperty("id").GetString();

        Assert.Equal(station, started.GetProperty("url").GetString());
        Assert.True(started.GetProperty("direct").GetBoolean());
        Assert.Null(started.GetProperty("ingestUrl").GetString());

        await client.PostAsJsonAsync($"/streams/{id}/cast", new { speakerIds = new[] { "mini-1" } });

        var load = speakers.Devices["mini-1"].Received.Single(message => message.Type == "LOAD").Data();
        Assert.Equal(station, load["media"]!["contentId"]!.GetValue<string>());
        Assert.Equal("audio/aac", load["media"]!["contentType"]!.GetValue<string>());

        // Like a tab stream, it ends when its last speaker disconnects.
        await client.PostAsync("/speakers/mini-1/stop", null);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>("/status")).GetProperty("streams").EnumerateArray());
    }

    [Theory]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("blob:https://nederland.fm/1234")]
    [InlineData("not a url")]
    [InlineData(null)]
    public async Task RefusesADirectStreamThatIsNoWebAddress(string? url)
    {
        var response = await client.PostAsJsonAsync("/streams/url", new { url, name = "x" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task PlaysATabStreamOnABluetoothSpeakerOfThisPc()
    {
        var options = new AudioEngineOptions { ControlPort = FreePort(), StreamPort = FreePort(), StreamHost = "127.0.0.1", LanAddress = "127.0.0.1" };
        var system = new FakeAudioSystem();
        var fakeSpeakers = new FakeSpeakers();
        await using var kestrel = AudioApi.Build(options, system, fakeSpeakers);
        await kestrel.StartAsync();
        using var control = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{options.ControlPort}") };
        control.DefaultRequestHeaders.Add(AudioApi.Header, "1");
        await control.PostAsync("/speakers/scan", null);

        var started = await (await control.PostAsJsonAsync("/ingest", new { name = "Radio", sampleRate = 48000, channels = 2 })).Content.ReadFromJsonAsync<JsonElement>();
        var id = started.GetProperty("id").GetString();
        const string bluetooth = "{0.0.0.00000000}.{mini}";

        var local = await (await control.PostAsJsonAsync($"/streams/{id}/local", new { outputId = bluetooth })).Content.ReadFromJsonAsync<JsonElement>();

        // The paired speaker was connected first, then plays the stream's format.
        Assert.Equal([bluetooth], system.Connected);
        var player = Assert.Single(system.Players);
        Assert.Equal(48000, player.Format.SampleRate);
        Assert.Equal(bluetooth, local.GetProperty("localOutputs")[0].GetString());

        using var tab = new System.Net.WebSockets.ClientWebSocket();
        await tab.ConnectAsync(new Uri(started.GetProperty("ingestUrl").GetString()!), CancellationToken.None);
        await tab.SendAsync(new byte[4000], System.Net.WebSockets.WebSocketMessageType.Binary, true, CancellationToken.None);
        for (var i = 0; i < 50 && player.BytesPlayed < 4000; i++)
        {
            await Task.Delay(20);
        }

        Assert.Equal(4000, player.BytesPlayed);

        // A speaker that disconnects doesn't end the stream while the Bluetooth speaker still plays it.
        await control.PostAsJsonAsync($"/streams/{id}/cast", new { speakerIds = new[] { "mini-1" } });
        await control.PostAsync("/speakers/mini-1/stop", null);
        Assert.Single((await control.GetFromJsonAsync<JsonElement>("/status")).GetProperty("streams").EnumerateArray());

        await control.DeleteAsync($"/streams/{id}/local/{Uri.EscapeDataString(bluetooth)}");
        Assert.True(player.Disposed);

        await tab.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        await kestrel.StopAsync();
    }

    [Fact]
    public async Task StoppingATabStreamStopsItsLocalOutputs()
    {
        var started = await (await client.PostAsJsonAsync("/ingest", new { name = "Radio", sampleRate = 44100, channels = 2 })).Content.ReadFromJsonAsync<JsonElement>();
        var id = started.GetProperty("id").GetString();
        await client.PostAsJsonAsync($"/streams/{id}/local", new { outputId = "{0.0.0.00000000}.{speakers}" });

        await client.DeleteAsync($"/streams/{id}");

        Assert.True(Assert.Single(audio.Players).Disposed);
    }

    [Fact]
    public async Task RefusesALocalOutputForAnAppOrDirectStream()
    {
        var direct = await (await client.PostAsJsonAsync("/streams/url", new { url = "https://example.com/radio.mp3", name = "Radio" })).Content.ReadFromJsonAsync<JsonElement>();

        var response = await client.PostAsJsonAsync($"/streams/{direct.GetProperty("id").GetString()}/local", new { outputId = "{0.0.0.00000000}.{speakers}" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(audio.Players);
    }

    [Fact]
    public async Task StoppingAStreamStopsItsSpeakers()
    {
        var started = await (await client.PostAsJsonAsync("/ingest", new { name = "Lofi", sampleRate = 48000, channels = 2 })).Content.ReadFromJsonAsync<JsonElement>();
        var id = started.GetProperty("id").GetString();
        await client.PostAsJsonAsync($"/streams/{id}/cast", new { speakerIds = new[] { "mini-1" } });

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/streams/{id}")).StatusCode);

        Assert.Null(speakers.Devices["mini-1"].AppId);
    }

    [Fact]
    public async Task ReportsAnUnreachableSpeaker()
    {
        speakers.Devices["mini-1"].Unreachable = true;

        var response = await client.GetAsync("/speakers/mini-1/status");

        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Equal("Cannot reach 192.168.1.21:8009.", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString());
    }

    private static int FreePort()
    {
        using var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    [Fact]
    public async Task RefusesUnknownStreamsAndApps()
    {
        using var listener = app.GetTestClient();

        Assert.Equal(HttpStatusCode.NotFound, (await listener.GetAsync("/listen/0000.mp3")).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.PostAsJsonAsync("/streams", new { processId = 999 })).StatusCode);
    }

}
