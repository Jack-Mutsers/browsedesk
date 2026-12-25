using System.Net;
using System.Xml;
using System.Xml.Linq;

namespace BrowseDesk.Audio.Sonos;

/// <param name="Code">The speaker's own error number, when it refused a command.</param>
public sealed class SonosException(string message, int? code = null) : SpeakerException(message)
{
    /// <summary>"Transition not available": there was nothing to stop (or the stream to play could not be opened).</summary>
    public const int NothingToStop = 701;

    public int? Code { get; } = code;
}

/// <summary>A speaker in a household. A hidden one (the second of a stereo pair, a Sub) follows another and can't be used by itself.</summary>
public sealed record SonosMember(string Id, string Name, string Host, bool Hidden);

/// <summary>Speakers that play in sync. The coordinator gets the play and stop commands; a speaker on its own is a group of one.</summary>
public sealed record SonosGroup(string CoordinatorId, IReadOnlyList<SonosMember> Members)
{
    public SonosMember Coordinator => Members.FirstOrDefault(member => member.Id == CoordinatorId) ?? Members[0];

    public IEnumerable<string> VisibleIds => Members.Where(member => !member.Hidden).Select(member => member.Id);
}

/// <param name="State">PLAYING, TRANSITIONING (connecting), PAUSED_PLAYBACK or STOPPED.</param>
/// <param name="Uri">What the speaker was told to play, as Sonos writes it.</param>
public sealed record SonosPlayback(string State, string Uri, string? Title, string? Artist)
{
    public bool IsActive => State is "PLAYING" or "TRANSITIONING" or "PAUSED_PLAYBACK";

    /// <summary>The kind of source, for next to the title.</summary>
    public string Source => Uri switch
    {
        _ when Uri.Contains("spotify", StringComparison.OrdinalIgnoreCase) => "Spotify",
        _ when Uri.Contains("airplay", StringComparison.OrdinalIgnoreCase) => "AirPlay",
        _ when Uri.StartsWith("x-sonos-htastream:", StringComparison.Ordinal) => "TV",
        _ when Uri.StartsWith("x-rincon-stream:", StringComparison.Ordinal) => "Line-in",
        _ when Uri.StartsWith(SonosUri.Radio, StringComparison.Ordinal) || Uri.StartsWith("x-sonosapi-", StringComparison.Ordinal) => "Radio",
        _ => "Sonos",
    };
}

/// <summary>Web addresses as Sonos wants them.</summary>
public static class SonosUri
{
    /// <summary>Marks a live stream: it has no end, no length and can't be skipped through.</summary>
    public const string Radio = "x-rincon-mp3radio://";

    /// <summary>Sonos refuses a bare https address (error 714), but plays the same one behind the radio mark.</summary>
    public static string FromWeb(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? Radio + url["http://".Length..] : Radio + url;

    /// <summary>The web address again; anything else (a Spotify playlist, the queue) stays as it is.</summary>
    public static string ToWeb(string uri) =>
        !uri.StartsWith(Radio, StringComparison.Ordinal) ? uri
        : uri[Radio.Length..] is var rest && rest.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? rest : "http://" + rest;
}

/// <summary>Sends commands to Sonos speakers on the local network (UPnP over SOAP, port 1400).</summary>
public sealed class SonosClient(HttpClient http)
{
    public const int Port = 1400;

    private const string Transport = "AVTransport";
    private const string Rendering = "RenderingControl";
    private const string Topology = "ZoneGroupTopology";

    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Didl = "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Upnp = "urn:schemas-upnp-org:metadata-1-0/upnp/";
    private static readonly XNamespace Rincon = "urn:schemas-rinconnetworks-com:metadata-1-0/";

    /// <summary>
    /// Straight to the speakers (never through a proxy), and quick to give up on one that is off. One that is on may take
    /// its time: it only answers Play when it has the stream, or after some seven seconds that it can't get it.
    /// </summary>
    public static HttpClient CreateHttp() =>
        new(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3) }) { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>Every group in the household of this speaker.</summary>
    public async Task<IReadOnlyList<SonosGroup>> GroupsAsync(string host, CancellationToken cancellationToken)
    {
        var answer = await CallAsync(host, Topology, "GetZoneGroupState", cancellationToken);

        return ParseGroups(answer.Element("ZoneGroupState")?.Value);
    }

    /// <summary>The model name ("Sonos Move"), or null when the speaker doesn't say.</summary>
    public async Task<string?> ModelAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            var description = Parse(await http.GetStringAsync($"http://{host}:{Port}/xml/device_description.xml", cancellationToken));

            return description?.Descendants().FirstOrDefault(element => element.Name.LocalName == "modelName")?.Value;
        }
        catch (Exception exception) when (exception is HttpRequestException || IsTimeout(exception, cancellationToken))
        {
            return null;
        }
    }

    /// <summary>0 to 100.</summary>
    public async Task<int> VolumeAsync(string host, CancellationToken cancellationToken) =>
        int.TryParse((await CallAsync(host, Rendering, "GetVolume", cancellationToken, ("Channel", "Master"))).Element("CurrentVolume")?.Value, out var volume) ? volume : 0;

    public async Task<bool> MutedAsync(string host, CancellationToken cancellationToken) =>
        (await CallAsync(host, Rendering, "GetMute", cancellationToken, ("Channel", "Master"))).Element("CurrentMute")?.Value == "1";

    public Task SetVolumeAsync(string host, int volume, CancellationToken cancellationToken) =>
        CallAsync(host, Rendering, "SetVolume", cancellationToken, ("Channel", "Master"), ("DesiredVolume", Math.Clamp(volume, 0, 100).ToString()));

    public Task SetMutedAsync(string host, bool muted, CancellationToken cancellationToken) =>
        CallAsync(host, Rendering, "SetMute", cancellationToken, ("Channel", "Master"), ("DesiredMute", muted ? "1" : "0"));

    /// <summary>What a group plays; ask its coordinator, the others only know whom they follow.</summary>
    public async Task<SonosPlayback> PlaybackAsync(string host, CancellationToken cancellationToken)
    {
        var state = StateAsync(host, cancellationToken);
        var media = CallAsync(host, Transport, "GetMediaInfo", cancellationToken);
        var position = CallAsync(host, Transport, "GetPositionInfo", cancellationToken);
        await Task.WhenAll(state, media, position);

        var (title, artist) = NowPlaying(position.Result.Element("TrackURI")?.Value, position.Result.Element("TrackMetaData")?.Value, media.Result.Element("CurrentURIMetaData")?.Value);

        return new SonosPlayback(state.Result, media.Result.Element("CurrentURI")?.Value ?? string.Empty, title, artist);
    }

    public async Task<string> StateAsync(string host, CancellationToken cancellationToken) =>
        (await CallAsync(host, Transport, "GetTransportInfo", cancellationToken)).Element("CurrentTransportState")?.Value ?? "STOPPED";

    /// <summary>
    /// Loads a live stream. The title is what the Sonos app shows for it. As radio a speaker buffers seconds of it first; our
    /// WAV stream is loaded as a file, which it plays at once.
    /// </summary>
    public Task LoadAsync(string host, PlayRequest request, CancellationToken cancellationToken) =>
        CallAsync(host, Transport, "SetAVTransportURI", cancellationToken,
            ("CurrentURI", request.IsLiveWav ? request.Url : SonosUri.FromWeb(request.Url)),
            ("CurrentURIMetaData", request.IsLiveWav ? FileMetadata(request) : RadioMetadata(request.Title)));

    public Task PlayAsync(string host, CancellationToken cancellationToken) => CallAsync(host, Transport, "Play", cancellationToken, ("Speed", "1"));

    public async Task StopAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            await CallAsync(host, Transport, "Stop", cancellationToken);
        }
        catch (SonosException exception) when (exception.Code == SonosException.NothingToStop)
        {
        }
    }

    /// <summary>Lets a speaker play along with another one's group.</summary>
    public Task JoinAsync(string host, string coordinatorId, CancellationToken cancellationToken) =>
        CallAsync(host, Transport, "SetAVTransportURI", cancellationToken, ("CurrentURI", "x-rincon:" + coordinatorId), ("CurrentURIMetaData", string.Empty));

    /// <summary>Takes a speaker out of its group, silent; the others play on, with a new coordinator when it was this one.</summary>
    public Task LeaveAsync(string host, CancellationToken cancellationToken) =>
        CallAsync(host, Transport, "BecomeCoordinatorOfStandaloneGroup", cancellationToken);

    public static IReadOnlyList<SonosGroup> ParseGroups(string? state)
    {
        var groups = new List<SonosGroup>();
        foreach (var group in Parse(state)?.DescendantsAndSelf("ZoneGroup") ?? [])
        {
            // A Boost or Bridge is in the list too, but makes no sound.
            var members = group.Elements("ZoneGroupMember")
                .Where(member => (string?)member.Attribute("IsZoneBridge") != "1")
                .Select(member => (Id: (string?)member.Attribute("UUID"), Name: (string?)member.Attribute("ZoneName"), Location: (string?)member.Attribute("Location"),
                    Hidden: (string?)member.Attribute("Invisible") == "1"))
                .Where(member => !string.IsNullOrEmpty(member.Id) && Uri.TryCreate(member.Location, UriKind.Absolute, out _))
                .Select(member => new SonosMember(member.Id!, member.Name is { Length: > 0 } name ? name : "Sonos", new Uri(member.Location!).Host, member.Hidden))
                .ToList();
            if (members.Count > 0)
            {
                groups.Add(new SonosGroup((string?)group.Attribute("Coordinator") ?? members[0].Id, members));
            }
        }

        return groups;
    }

    /// <summary>The song when the station tells it, else the title of the track or of the station.</summary>
    public static (string? Title, string? Artist) NowPlaying(string? trackUri, string? trackMetadata, string? sourceMetadata)
    {
        var track = Parse(trackMetadata);

        // While it connects Sonos puts a code there, such as ZPSTR_BUFFERING.
        if (Text(track, Rincon + "streamContent") is { } song && !song.StartsWith("ZPSTR_", StringComparison.Ordinal))
        {
            // Some stations send "TYPE=SNG|TITLE Song|ARTIST Someone|ALBUM ...", most "Someone - Song".
            var fields = song.Split('|');
            if (Field(fields, "TITLE ") is { } title)
            {
                return (title, Field(fields, "ARTIST "));
            }

            var split = song.IndexOf(" - ", StringComparison.Ordinal);

            return split > 0 && song[(split + 3)..].Trim() is { Length: > 0 } name ? (name, song[..split].Trim()) : (song, null);
        }

        // Without a real title Sonos gives the last part of the stream's address, such as "listen.mp3?id=1".
        if (Text(track, Dc + "title") is { } own && trackUri?.Contains("/" + own, StringComparison.Ordinal) != true)
        {
            return (own, Text(track, Dc + "creator"));
        }

        return (Text(Parse(sourceMetadata), Dc + "title"), null);

        static string? Text(XElement? metadata, XName name) => metadata?.Descendants(name).FirstOrDefault()?.Value.Trim() is { Length: > 0 } text ? text : null;
        static string? Field(string[] fields, string name) =>
            fields.FirstOrDefault(field => field.StartsWith(name, StringComparison.Ordinal))?[name.Length..].Trim() is { Length: > 0 } value ? value : null;
    }

    /// <summary>The title as Sonos keeps it with a radio stream; without it the Sonos app shows an unknown item.</summary>
    private static string RadioMetadata(string title) =>
        new XElement(Didl + "DIDL-Lite", new XAttribute(XNamespace.Xmlns + "dc", Dc), new XAttribute(XNamespace.Xmlns + "upnp", Upnp), new XAttribute(XNamespace.Xmlns + "r", Rincon),
            new XElement(Didl + "item", new XAttribute("id", "R:0/0/0"), new XAttribute("parentID", "R:0/0"), new XAttribute("restricted", "true"),
                new XElement(Dc + "title", title),
                new XElement(Upnp + "class", "object.item.audioItem.audioBroadcast"),
                new XElement(Didl + "desc", new XAttribute("id", "cdudn"), new XAttribute("nameSpace", Rincon), "SA_RINCON65031_"))).ToString(SaveOptions.DisableFormatting);

    private static string FileMetadata(PlayRequest request) =>
        new XElement(Didl + "DIDL-Lite", new XAttribute(XNamespace.Xmlns + "dc", Dc), new XAttribute(XNamespace.Xmlns + "upnp", Upnp),
            new XElement(Didl + "item", new XAttribute("id", "1"), new XAttribute("parentID", "0"), new XAttribute("restricted", "1"),
                new XElement(Dc + "title", request.Title),
                request.Artist is null ? null : new XElement(Dc + "creator", request.Artist),
                new XElement(Didl + "res", new XAttribute("protocolInfo", $"http-get:*:{request.ContentType}:*"), request.Url),
                new XElement(Upnp + "class", "object.item.audioItem.musicTrack"))).ToString(SaveOptions.DisableFormatting);

    private async Task<XElement> CallAsync(string host, string service, string action, CancellationToken cancellationToken, params (string Name, string Value)[] arguments)
    {
        var type = $"urn:schemas-upnp-org:service:{service}:1";
        XNamespace ns = type;
        var command = new XElement(ns + action, new XAttribute(XNamespace.Xmlns + "u", type));
        if (service != Topology)
        {
            command.Add(new XElement("InstanceID", 0));
        }

        command.Add(arguments.Select(argument => new XElement(argument.Name, argument.Value)));
        var envelope = new XElement(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "s", Soap), new XAttribute(Soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
            new XElement(Soap + "Body", command));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{host}:{Port}/{(service == Topology ? string.Empty : "MediaRenderer/")}{service}/Control")
        {
            Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), System.Text.Encoding.UTF8, "text/xml"),
        };
        request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{type}#{action}\"");

        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            var body = Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (response.StatusCode == HttpStatusCode.OK && body?.Descendants(ns + (action + "Response")).FirstOrDefault() is { } answer)
            {
                return answer;
            }

            var code = int.TryParse(body?.Descendants().FirstOrDefault(element => element.Name.LocalName == "errorCode")?.Value, out var number) ? number : (int?)null;
            throw new SonosException($"The speaker refused {Describe(action)} ({(code is null ? $"HTTP {(int)response.StatusCode}" : $"error {code}")}).", code);
        }
        catch (Exception exception) when (exception is HttpRequestException || IsTimeout(exception, cancellationToken))
        {
            throw new SonosException($"Cannot reach the speaker at {host}.");
        }
    }

    private static string Describe(string action) => action switch
    {
        "SetAVTransportURI" => "to load the stream",
        "Play" => "to play",
        "Stop" => "to stop",
        "BecomeCoordinatorOfStandaloneGroup" => "to leave its group",
        "SetVolume" or "SetMute" => "to change its volume",
        _ => "to answer",
    };

    /// <summary>HttpClient's own time limit, not a caller that gave up.</summary>
    private static bool IsTimeout(Exception exception, CancellationToken cancellationToken) => exception is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    private static XElement? Parse(string? xml)
    {
        try
        {
            return string.IsNullOrWhiteSpace(xml) ? null : XElement.Parse(xml);
        }
        catch (XmlException)
        {
            // "NOT_IMPLEMENTED", or something else that isn't XML.
            return null;
        }
    }
}
