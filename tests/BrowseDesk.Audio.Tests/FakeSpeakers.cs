using System.Text.Json.Nodes;
using System.Threading.Channels;
using BrowseDesk.Audio.Cast;

namespace BrowseDesk.Audio.Tests;

/// <summary>
/// A simulated Cast speaker: answers receiver and media requests from its own state and sends a heartbeat PING
/// before the first reply. Messages go through the real codec.
/// </summary>
public sealed class FakeCastDevice : ICastConnector, ICastTransport
{
    private readonly Channel<CastMessage> outbox = Channel.CreateUnbounded<CastMessage>();
    private bool pinged;

    public double Volume { get; set; } = 0.3;

    public bool Muted { get; set; }

    public string? AppId { get; set; }

    public string? PlayerState { get; set; }

    public string? ContentId { get; set; }

    /// <summary>Device ids the device reports as its group members, with dashes like a real one.</summary>
    public string[] Members { get; set; } = [];

    public bool Unreachable { get; set; }

    public List<CastMessage> Received { get; } = [];

    public Task<ICastTransport> ConnectAsync(string host, int port, CancellationToken cancellationToken) =>
        Unreachable ? throw new CastException($"Cannot reach {host}:{port}.") : Task.FromResult<ICastTransport>(this);

    public Task SendAsync(CastMessage message, CancellationToken cancellationToken)
    {
        var encoded = CastMessageCodec.Encode(message);
        message = CastMessageCodec.Decode(encoded.AsSpan(4));
        Received.Add(message);
        var data = message.Data();
        var requestId = data["requestId"]?.GetValue<int>();

        if (!pinged)
        {
            pinged = true;
            Reply(CastClient.NsHeartbeat, new JsonObject { ["type"] = "PING" });
        }

        switch ((message.Namespace, message.Type))
        {
            case (CastClient.NsReceiver, "GET_STATUS"):
                ReceiverStatus(requestId);
                break;
            case (CastClient.NsReceiver, "SET_VOLUME"):
                Volume = data["volume"]?["level"]?.GetValue<double>() ?? Volume;
                Muted = data["volume"]?["muted"]?.GetValue<bool>() ?? Muted;
                ReceiverStatus(requestId);
                break;
            case (CastClient.NsReceiver, "LAUNCH"):
                AppId = data["appId"]!.GetValue<string>();
                ReceiverStatus(requestId);
                break;
            case (CastClient.NsReceiver, "STOP"):
                AppId = null;
                PlayerState = null;
                ReceiverStatus(requestId);
                break;
            case (CastClient.NsMultizone, "GET_STATUS"):
                var devices = new JsonArray([.. Members.Select(id => new JsonObject { ["deviceId"] = id })]);
                Reply(CastClient.NsMultizone, new JsonObject { ["type"] = "MULTIZONE_STATUS", ["requestId"] = requestId, ["status"] = new JsonObject { ["devices"] = devices } });
                break;
            case (CastClient.NsMedia, "GET_STATUS"):
                MediaStatus(requestId);
                break;
            case (CastClient.NsMedia, "LOAD"):
                PlayerState = "PLAYING";
                ContentId = data["media"]!["contentId"]!.GetValue<string>();
                MediaStatus(requestId);
                break;
        }

        return Task.CompletedTask;
    }

    public async Task<CastMessage?> ReceiveAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await outbox.Reader.ReadAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public IEnumerable<string?> RequestTypes() => Received.Select(message => message.Type).Where(type => type is not null);

    private void ReceiverStatus(int? requestId)
    {
        var applications = new JsonArray();
        if (AppId is not null)
        {
            applications.Add(new JsonObject
            {
                ["appId"] = AppId,
                ["displayName"] = AppId == CastClient.MediaReceiverApp ? "Default Media Receiver" : "Spotify",
                ["sessionId"] = "session-1",
                ["transportId"] = "transport-1",
                ["namespaces"] = new JsonArray(new JsonObject { ["name"] = CastClient.NsMedia }),
            });
        }

        Reply(CastClient.NsReceiver, new JsonObject
        {
            ["type"] = "RECEIVER_STATUS",
            ["requestId"] = requestId,
            ["status"] = new JsonObject
            {
                ["applications"] = applications,
                ["volume"] = new JsonObject { ["level"] = Volume, ["muted"] = Muted },
            },
        });
    }

    private void MediaStatus(int? requestId)
    {
        var status = new JsonArray();
        if (PlayerState is not null)
        {
            status.Add(new JsonObject
            {
                ["mediaSessionId"] = 7,
                ["playerState"] = PlayerState,
                ["media"] = new JsonObject { ["contentId"] = ContentId, ["metadata"] = new JsonObject { ["title"] = "Lofi", ["artist"] = "Lofi Girl" } },
            });
        }

        Reply(CastClient.NsMedia, new JsonObject { ["type"] = "MEDIA_STATUS", ["requestId"] = requestId, ["status"] = status });
    }

    private void Reply(string ns, JsonObject payload) =>
        outbox.Writer.TryWrite(new CastMessage(CastClient.Receiver, CastClient.Sender, ns, payload.ToJsonString()));
}

/// <summary>Speakers for the API tests: a fixed list, each backed by its own simulated device.</summary>
public sealed class FakeSpeakers : ISpeakers
{
    public Dictionary<string, Speaker> Known { get; } = new()
    {
        ["mini-1"] = new Speaker("mini-1", "Ontwikkelaars", "Google Nest Mini", "192.168.1.21", 8009),
    };

    public List<Speaker> OnNetwork { get; } =
    [
        new Speaker("mini-1", "Ontwikkelaars", "Google Nest Mini", "192.168.1.21", 8009),
        new Speaker("mini-2", "Ontwerpers", "Google Nest Mini", "192.168.1.53", 8009),
    ];

    public Dictionary<string, FakeCastDevice> Devices { get; } = new()
    {
        ["mini-1"] = new FakeCastDevice(),
        ["mini-2"] = new FakeCastDevice(),
    };

    /// <summary>Adds a group; as with real ones, a member drops what it plays itself when the group starts playing.</summary>
    public FakeCastDevice AddGroup(string id, params string[] members)
    {
        Known[id] = new Speaker(id, "Kantoor", "Google Cast Group", "192.168.1.53", 32213);
        return Devices[id] = new FakeCastDevice { Members = members };
    }

    public IReadOnlyList<Speaker> List() => [.. Known.Values.OrderBy(speaker => speaker.Name)];

    public Task<IReadOnlyList<Speaker>> ScanAsync(CancellationToken cancellationToken)
    {
        foreach (var speaker in OnNetwork)
        {
            Known[speaker.Id] = speaker;
        }

        return Task.FromResult(List());
    }

    public Task<SpeakerStatus> StatusAsync(string id, CancellationToken cancellationToken) => With(id, client => client.StatusAsync(cancellationToken));

    public Task SetVolumeAsync(string id, double level, CancellationToken cancellationToken) => With(id, client => client.SetVolumeAsync(level, cancellationToken));

    public Task SetMutedAsync(string id, bool muted, CancellationToken cancellationToken) => With(id, client => client.SetMutedAsync(muted, cancellationToken));

    public async Task PlayAsync(string id, string url, string contentType, string title, string? artist, CancellationToken cancellationToken)
    {
        await With(id, client => client.PlayAsync(url, contentType, title, artist, cancellationToken));
        foreach (var member in Devices[id].Members)
        {
            (Devices[member].AppId, Devices[member].PlayerState, Devices[member].ContentId) = (null, null, null);
        }
    }

    public Task<IReadOnlyList<string>> MembersAsync(string groupId, CancellationToken cancellationToken) => With(groupId, client => client.MembersAsync(cancellationToken));

    public Task StopAsync(string id, CancellationToken cancellationToken) => With(id, client => client.StopAsync(cancellationToken));

    private async Task With(string id, Func<CastClient, Task> action) => await With(id, async client => { await action(client); return true; });

    private async Task<T> With<T>(string id, Func<CastClient, Task<T>> action)
    {
        if (!Known.TryGetValue(id, out var speaker))
        {
            throw new CastException("That speaker is unknown. Scan for speakers first.");
        }

        await using var client = await CastClient.ConnectAsync(Devices[id], speaker.Host, speaker.Port, CancellationToken.None, TimeSpan.FromSeconds(2));

        return await action(client);
    }
}
