using System.Text.Json.Nodes;

namespace BrowseDesk.Audio.Cast;

/// <summary>What a speaker is doing: its volume, the app on it and what that app plays (title and artist, when the app says).</summary>
public sealed record SpeakerStatus(double Volume, bool Muted, string? AppId, string? AppName, string? MediaState, string? MediaTitle, string? MediaArtist, string? MediaUrl);

/// <summary>
/// Talks the Cast v2 protocol with one speaker over one connection: volume, mute, and playing a URL through Google's
/// Default Media Receiver. Playback keeps going on the speaker after the connection closes.
/// </summary>
public sealed class CastClient : IAsyncDisposable
{
    public const string Sender = "sender-0";
    public const string Receiver = "receiver-0";
    public const string MediaReceiverApp = "CC1AD845";
    public const string NsConnection = "urn:x-cast:com.google.cast.tp.connection";
    public const string NsHeartbeat = "urn:x-cast:com.google.cast.tp.heartbeat";
    public const string NsReceiver = "urn:x-cast:com.google.cast.receiver";
    public const string NsMedia = "urn:x-cast:com.google.cast.media";
    public const string NsMultizone = "urn:x-cast:com.google.cast.multizone";

    private static readonly string[] ErrorTypes = ["LAUNCH_ERROR", "LOAD_FAILED", "LOAD_CANCELLED", "INVALID_REQUEST", "INVALID_PLAYER_STATE"];

    private readonly ICastTransport transport;
    private readonly TimeSpan timeout;
    private readonly HashSet<string> connected = [];
    private int requestId;

    private CastClient(ICastTransport transport, TimeSpan timeout)
    {
        this.transport = transport;
        this.timeout = timeout;
    }

    public static async Task<CastClient> ConnectAsync(ICastConnector connector, string host, int port, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var client = new CastClient(await connector.ConnectAsync(host, port, cancellationToken), timeout ?? TimeSpan.FromSeconds(10));
        await client.ConnectToAsync(Receiver, cancellationToken);

        return client;
    }

    public async Task<SpeakerStatus> StatusAsync(CancellationToken cancellationToken)
    {
        var receiver = await ReceiverStatusAsync(cancellationToken);
        var app = receiver["applications"]?.AsArray().FirstOrDefault() as JsonObject;
        var volume = receiver["volume"] as JsonObject;
        JsonObject? media = null;

        if (app is not null && SupportsMedia(app))
        {
            var transportId = app["transportId"]!.GetValue<string>();
            await ConnectToAsync(transportId, cancellationToken);
            var reply = await RequestAsync(NsMedia, transportId, new JsonObject { ["type"] = "GET_STATUS" }, cancellationToken);
            media = reply["status"]?.AsArray().FirstOrDefault() as JsonObject;
        }

        var idle = app?["isIdleScreen"]?.GetValue<bool>() == true;

        return new SpeakerStatus(
            Math.Round(volume?["level"]?.GetValue<double>() ?? 0, 2),
            volume?["muted"]?.GetValue<bool>() ?? false,
            app is null || idle ? null : app["appId"]?.GetValue<string>(),
            app is null || idle ? null : app["displayName"]?.GetValue<string>(),
            media?["playerState"]?.GetValue<string>(),
            media?["media"]?["metadata"]?["title"]?.GetValue<string>(),
            Artist(media?["media"]?["metadata"] as JsonObject),
            media?["media"]?["contentId"]?.GetValue<string>());
    }

    /// <summary>The device ids in a speaker group, written like the ids in the mDNS answers (no dashes).</summary>
    public async Task<IReadOnlyList<string>> MembersAsync(CancellationToken cancellationToken)
    {
        var reply = await RequestAsync(NsMultizone, Receiver, new JsonObject { ["type"] = "GET_STATUS" }, cancellationToken);

        return [.. (reply["status"]?["devices"] as JsonArray ?? [])
            .Select(device => device?["deviceId"]?.GetValue<string>().Replace("-", string.Empty).ToLowerInvariant())
            .OfType<string>()];
    }

    public Task SetVolumeAsync(double level, CancellationToken cancellationToken) =>
        RequestAsync(NsReceiver, Receiver, new JsonObject { ["type"] = "SET_VOLUME", ["volume"] = new JsonObject { ["level"] = Math.Clamp(level, 0, 1) } }, cancellationToken);

    public Task SetMutedAsync(bool muted, CancellationToken cancellationToken) =>
        RequestAsync(NsReceiver, Receiver, new JsonObject { ["type"] = "SET_VOLUME", ["volume"] = new JsonObject { ["muted"] = muted } }, cancellationToken);

    /// <summary>Plays a URL as a live stream on the Default Media Receiver, launching it when needed.</summary>
    public async Task PlayAsync(string url, string contentType, string title, string? artist, CancellationToken cancellationToken)
    {
        var app = await LaunchAsync(MediaReceiverApp, cancellationToken);
        await RequestAsync(NsMedia, app["transportId"]!.GetValue<string>(), new JsonObject
        {
            ["type"] = "LOAD",
            ["autoplay"] = true,
            ["media"] = new JsonObject
            {
                ["contentId"] = url,
                ["contentType"] = contentType,
                ["streamType"] = "LIVE",
                ["metadata"] = new JsonObject { ["metadataType"] = 3, ["title"] = title, ["artist"] = artist },
            },
        }, cancellationToken);
    }

    /// <summary>Closes whatever app runs on the speaker, which stops its playback.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var app = (await ReceiverStatusAsync(cancellationToken))["applications"]?.AsArray().FirstOrDefault() as JsonObject;
        if (app is not null && app["isIdleScreen"]?.GetValue<bool>() != true)
        {
            await RequestAsync(NsReceiver, Receiver, new JsonObject { ["type"] = "STOP", ["sessionId"] = app["sessionId"]!.GetValue<string>() }, cancellationToken);
        }
    }

    public ValueTask DisposeAsync() => transport.DisposeAsync();

    private async Task<JsonObject> ReceiverStatusAsync(CancellationToken cancellationToken) =>
        (await RequestAsync(NsReceiver, Receiver, new JsonObject { ["type"] = "GET_STATUS" }, cancellationToken))["status"] as JsonObject ?? [];

    private async Task<JsonObject> LaunchAsync(string appId, CancellationToken cancellationToken)
    {
        var status = await ReceiverStatusAsync(cancellationToken);

        for (var attempt = 0; attempt < 10; attempt++)
        {
            var app = status["applications"]?.AsArray().OfType<JsonObject>()
                .FirstOrDefault(candidate => candidate["appId"]?.GetValue<string>() == appId && candidate["transportId"] is not null);
            if (app is not null)
            {
                await ConnectToAsync(app["transportId"]!.GetValue<string>(), cancellationToken);
                return app;
            }

            if (attempt == 0)
            {
                status = (await RequestAsync(NsReceiver, Receiver, new JsonObject { ["type"] = "LAUNCH", ["appId"] = appId }, cancellationToken))["status"] as JsonObject ?? [];
            }
            else
            {
                await Task.Delay(300, cancellationToken);
                status = await ReceiverStatusAsync(cancellationToken);
            }
        }

        throw new CastException("The speaker did not start the media player.");
    }

    /// <summary>Music apps (Spotify, TuneIn) report the artist; other apps at most a subtitle.</summary>
    private static string? Artist(JsonObject? metadata) =>
        (metadata?["artist"] ?? metadata?["albumArtist"] ?? metadata?["subtitle"])?.GetValue<string>();

    private static bool SupportsMedia(JsonObject app) =>
        app["transportId"] is not null
        && (app["namespaces"]?.AsArray().Any(ns => ns?["name"]?.GetValue<string>() == NsMedia) ?? false);

    private async Task ConnectToAsync(string destination, CancellationToken cancellationToken)
    {
        if (connected.Add(destination))
        {
            await transport.SendAsync(CastMessage.Json(Sender, destination, NsConnection, new { type = "CONNECT" }), cancellationToken);
        }
    }

    /// <summary>Sends a request and waits for the reply carrying the same requestId, answering heartbeats meanwhile.</summary>
    private async Task<JsonObject> RequestAsync(string ns, string destination, JsonObject payload, CancellationToken cancellationToken)
    {
        var id = ++requestId;
        payload["requestId"] = id;
        await transport.SendAsync(new CastMessage(Sender, destination, ns, payload.ToJsonString()), cancellationToken);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        while (await transport.ReceiveAsync(deadline.Token) is { } message)
        {
            var data = message.Data();
            var type = data["type"]?.GetValue<string>();

            if (message.Namespace == NsHeartbeat && type == "PING")
            {
                await transport.SendAsync(CastMessage.Json(Sender, message.SourceId, NsHeartbeat, new { type = "PONG" }), cancellationToken);
                continue;
            }

            if (message.Namespace == NsConnection && type == "CLOSE")
            {
                connected.Remove(message.SourceId);
                if (message.SourceId == destination)
                {
                    throw new CastException("The speaker closed the connection.");
                }

                continue;
            }

            if (data["requestId"]?.GetValue<int>() != id)
            {
                continue;
            }

            if (type is not null && ErrorTypes.Contains(type))
            {
                throw new CastException($"The speaker refused {payload["type"]!.GetValue<string>().ToLowerInvariant()}: {type}.");
            }

            return data;
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new CastException("The speaker did not answer in time.");
    }
}
