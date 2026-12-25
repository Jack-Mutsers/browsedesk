using System.Text;
using BrowseDesk.Audio.Cast;

namespace BrowseDesk.Audio.Tests;

public class CastMessageCodecTests
{
    [Fact]
    public void EncodesInProtobufWireFormat()
    {
        var encoded = CastMessageCodec.Encode(new CastMessage("s", "r", "n", "{}"));

        Assert.Equal("00000011" + "0800" + "120173" + "1a0172" + "22016e" + "2800" + "32027b7d", Convert.ToHexString(encoded).ToLowerInvariant());
    }

    [Fact]
    public void RoundTripsLongPayloads()
    {
        var message = new CastMessage("sender-0", "receiver-0", CastClient.NsReceiver, "{\"text\":\"" + new string('a', 300) + "\"}");

        Assert.Equal(message, CastMessageCodec.Decode(CastMessageCodec.Encode(message).AsSpan(4)));
    }

    [Fact]
    public void RejectsTruncatedMessages()
    {
        var body = CastMessageCodec.Encode(new CastMessage("a", "b", "c", "{\"type\":\"PONG\"}"))[4..];

        Assert.Throws<CastException>(() => CastMessageCodec.Decode(body.AsSpan()[..^3]));
    }
}

public class SpeakerDiscoveryTests
{
    private static byte[] Name(string name) => [.. name.Split('.').SelectMany(label => new[] { (byte)label.Length }.Concat(Encoding.ASCII.GetBytes(label))), 0];

    private static byte[] Record(byte[] name, ushort type, byte[] data) =>
        [.. name, (byte)(type >> 8), (byte)type, 0x80, 1, 0, 0, 0, 120, (byte)(data.Length >> 8), (byte)data.Length, .. data];

    private static byte[] Txt(params string[] entries) => [.. entries.SelectMany(entry => new[] { (byte)entry.Length }.Concat(Encoding.ASCII.GetBytes(entry)))];

    [Fact]
    public void BuildsAPtrQueryForTheCastService() =>
        Assert.Equal([0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, .. Name(SpeakerDiscovery.Service), 0, 12, 0, 1], SpeakerDiscovery.Query());

    [Fact]
    public void ReadsSpeakersFromAnMdnsResponse()
    {
        var instance = Name("Google-Nest-Mini-abc._googlecast._tcp.local");
        var target = Name("abc.local");
        byte[] packet =
        [
            0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 3,
            .. Record(Name(SpeakerDiscovery.Service), 12, [20, .. Encoding.ASCII.GetBytes("Google-Nest-Mini-abc"), 0xC0, 0x0C]),
            .. Record(instance, 16, Txt("id=abc", "md=Google Nest Mini", "fn=Ontwikkelaars")),
            .. Record(instance, 33, [0, 0, 0, 0, 0x1F, 0x49, .. target]),
            .. Record(target, 1, [192, 168, 1, 21]),
        ];

        Assert.Equal([new Speaker("abc", "Ontwikkelaars", "Google Nest Mini", "192.168.1.21", 8009)], SpeakerDiscovery.ParseResponse(packet, "10.0.0.1"));
    }

    [Fact]
    public void FallsBackToTheSenderAndDefaultPort()
    {
        byte[] packet = [0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, .. Record(Name("Group-xyz._googlecast._tcp.local"), 16, Txt("id=xyz", "fn=Kantoor"))];

        Assert.Equal([new Speaker("xyz", "Kantoor", "", "192.168.1.53", 8009)], SpeakerDiscovery.ParseResponse(packet, "192.168.1.53"));
    }

    [Fact]
    public void IgnoresOtherServicesAndGarbage()
    {
        byte[] printer = [0, 0, 0x84, 0, 0, 0, 0, 1, 0, 0, 0, 0, .. Record(Name("Printer._ipp._tcp.local"), 16, Txt("id=p"))];

        Assert.Empty(SpeakerDiscovery.ParseResponse(printer, "192.168.1.9"));
        Assert.Empty(SpeakerDiscovery.ParseResponse([0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0x3F], "192.168.1.9"));
        Assert.Empty(SpeakerDiscovery.ParseResponse([1, 2, 3], "192.168.1.9"));
    }
}

public class CastClientTests
{
    private static Task<CastClient> Connect(FakeCastDevice device) =>
        CastClient.ConnectAsync(device, "192.168.1.21", 8009, CancellationToken.None, TimeSpan.FromSeconds(2));

    [Fact]
    public async Task ReadsTheStatusAndAnswersHeartbeats()
    {
        var device = new FakeCastDevice { AppId = CastClient.MediaReceiverApp, PlayerState = "PLAYING", ContentId = "http://pc/listen/a.mp3" };
        await using var client = await Connect(device);

        var status = await client.StatusAsync(CancellationToken.None);

        Assert.Equal(new SpeakerStatus(0.3, false, CastClient.MediaReceiverApp, "Default Media Receiver", "PLAYING", "Lofi", "Lofi Girl", "http://pc/listen/a.mp3"), status);
        Assert.Contains("PONG", device.RequestTypes());
    }

    [Fact]
    public async Task SetsVolumeAndMute()
    {
        var device = new FakeCastDevice();
        await using var client = await Connect(device);

        await client.SetVolumeAsync(1.4, CancellationToken.None);
        await client.SetMutedAsync(true, CancellationToken.None);

        Assert.Equal(1.0, device.Volume);
        Assert.True(device.Muted);
    }

    [Fact]
    public async Task LaunchesTheMediaPlayerAndPlaysALiveStream()
    {
        var device = new FakeCastDevice();
        await using var client = await Connect(device);

        await client.PlayAsync("http://192.168.1.38:47803/listen/t.mp3", "audio/mpeg", "Lofi tab", "Lofi Girl", CancellationToken.None);

        var load = device.Received.Single(message => message.Type == "LOAD");
        Assert.Equal("transport-1", load.DestinationId);
        Assert.Equal("LIVE", load.Data()["media"]!["streamType"]!.GetValue<string>());
        Assert.Contains("LAUNCH", device.RequestTypes());
        Assert.Equal("PLAYING", device.PlayerState);
    }

    [Fact]
    public async Task ReadsTheMembersOfAGroupAsSpeakerIds()
    {
        var group = new FakeCastDevice { Members = ["7577e2ed-48db-2696-9869-fa445f3f9244"] };
        await using var client = await CastClient.ConnectAsync(group, "host", 32213, CancellationToken.None);

        Assert.Equal(["7577e2ed48db26969869fa445f3f9244"], await client.MembersAsync(CancellationToken.None));
    }

    [Fact]
    public async Task StopsTheRunningApp()
    {
        var device = new FakeCastDevice { AppId = "CC32E753" };
        await using var client = await Connect(device);

        await client.StopAsync(CancellationToken.None);

        Assert.Null(device.AppId);
    }
}

public class SpeakerServiceTests : IDisposable
{
    private readonly string store = Path.Combine(Path.GetTempPath(), $"browsedesk-audio-test-{Guid.NewGuid():N}", "speakers.json");

    public void Dispose()
    {
        if (Directory.Exists(Path.GetDirectoryName(store)))
        {
            Directory.Delete(Path.GetDirectoryName(store)!, true);
        }
    }

    [Fact]
    public async Task RemembersScannedSpeakersAcrossRestarts()
    {
        var device = new FakeCastDevice();
        Task<IReadOnlyList<Speaker>> Discover(TimeSpan duration, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<Speaker>>([new Speaker("mini-1", "Ontwikkelaars", "Google Nest Mini", "192.168.1.21", 8009)]);

        await new SpeakerService(device, store, Discover).ScanAsync(CancellationToken.None);
        var restarted = new SpeakerService(device, store, (_, _) => Task.FromResult<IReadOnlyList<Speaker>>([]));

        Assert.Equal("Ontwikkelaars", Assert.Single(restarted.List()).Name);
        await restarted.SetVolumeAsync("mini-1", 0.4, CancellationToken.None);
        Assert.Equal(0.4, device.Volume);
    }

    [Fact]
    public async Task RefusesUnknownSpeakers()
    {
        var service = new SpeakerService(new FakeCastDevice(), store, (_, _) => Task.FromResult<IReadOnlyList<Speaker>>([]));

        var error = await Assert.ThrowsAsync<SpeakerException>(() => service.StatusAsync("nope", CancellationToken.None));
        Assert.Equal("That speaker is unknown. Scan for speakers first.", error.Message);
    }
}
