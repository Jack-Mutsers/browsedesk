using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace BrowseDesk.Audio;

/// <summary>A speaker did not do what it was asked, or could not be reached; the message is meant for the user.</summary>
public class SpeakerException(string message) : Exception(message);

/// <summary>The speaker systems the engine can play on.</summary>
public static class SpeakerBrand
{
    public const string Google = "google";

    public const string Sonos = "sonos";
}

/// <summary>A speaker (or a Google speaker group) on the local network.</summary>
public sealed record Speaker(string Id, string Name, string Model, string Host, int Port)
{
    /// <summary>The system it belongs to (<see cref="SpeakerBrand"/>).</summary>
    public string Brand { get; init; } = SpeakerBrand.Google;

    /// <summary>A group made in the Google Home app: it plays on its members, in sync.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsGroup => Model == "Google Cast Group";
}

/// <summary>What a speaker is doing: its volume, the app on it and what that app plays (title and artist, when the app says).</summary>
public sealed record SpeakerStatus(double Volume, bool Muted, string? AppId, string? AppName, string? MediaState, string? MediaTitle, string? MediaArtist, string? MediaUrl);

/// <summary>What speakers are told to play.</summary>
public sealed record PlayRequest(string Url, string ContentType, string Title, string? Artist)
{
    /// <summary>The engine's own WAV stream (<see cref="WavStream"/>): a speaker should play it at once, not buffer it as radio.</summary>
    public bool IsLiveWav { get; init; }
}

/// <summary>The speakers the engine knows and what it can do with them, so the HTTP API can be tested with a fake.</summary>
public interface ISpeakers
{
    IReadOnlyList<Speaker> List();

    /// <summary>Searches the network; found speakers are added or updated, known ones are kept.</summary>
    Task<IReadOnlyList<Speaker>> ScanAsync(CancellationToken cancellationToken);

    Task<SpeakerStatus> StatusAsync(string id, CancellationToken cancellationToken);

    /// <summary>The ids of the speakers in a Google group.</summary>
    Task<IReadOnlyList<string>> MembersAsync(string groupId, CancellationToken cancellationToken);

    Task SetVolumeAsync(string id, double level, CancellationToken cancellationToken);

    Task SetMutedAsync(string id, bool muted, CancellationToken cancellationToken);

    Task PlayAsync(string id, string url, string contentType, string title, string? artist, CancellationToken cancellationToken);

    /// <summary>Stops one speaker; speakers that play along with it play on.</summary>
    Task StopAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// The speaker's own system keeps speakers in sync (Sonos): it is played and stopped with
    /// <see cref="PlayTogetherAsync"/> and <see cref="StopTogetherAsync"/> instead of one by one.
    /// </summary>
    bool SyncsItself(string id) => false;

    /// <summary>Plays on these speakers in sync.</summary>
    /// <param name="playing">Speakers that were given this same URL before: the others join them, so the sound goes on.</param>
    Task<IReadOnlyList<CastResult>> PlayTogetherAsync(IReadOnlyList<string> ids, IReadOnlyCollection<string> playing, PlayRequest request, CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    /// <summary>Stops those of these speakers that (still) play <paramref name="url"/>.</summary>
    Task StopTogetherAsync(IReadOnlyCollection<string> ids, string url, CancellationToken cancellationToken) => throw new NotSupportedException();
}

/// <summary>
/// Several speaker systems as one: every speaker is handled by the system that knows it. A place usually has only one of
/// them, so a system that finds nothing, or can't search, never gets in the way of the others.
/// </summary>
public sealed class SpeakerSystems(params ISpeakers[] systems) : ISpeakers
{
    public IReadOnlyList<Speaker> List() => [.. systems.SelectMany(system => system.List()).OrderBy(speaker => speaker.Name, StringComparer.OrdinalIgnoreCase)];

    public async Task<IReadOnlyList<Speaker>> ScanAsync(CancellationToken cancellationToken)
    {
        var problems = await Task.WhenAll(systems.Select(async system =>
        {
            try
            {
                await system.ScanAsync(cancellationToken);
                return null;
            }
            catch (Exception exception) when (exception is SpeakerException or SocketException)
            {
                return exception;
            }
        }));

        return problems.All(problem => problem is not null)
            ? throw new SpeakerException(problems.FirstOrDefault()?.Message ?? "There is no speaker system to search for.")
            : List();
    }

    public Task<SpeakerStatus> StatusAsync(string id, CancellationToken cancellationToken) => For(id).StatusAsync(id, cancellationToken);

    public Task<IReadOnlyList<string>> MembersAsync(string groupId, CancellationToken cancellationToken) => For(groupId).MembersAsync(groupId, cancellationToken);

    public Task SetVolumeAsync(string id, double level, CancellationToken cancellationToken) => For(id).SetVolumeAsync(id, level, cancellationToken);

    public Task SetMutedAsync(string id, bool muted, CancellationToken cancellationToken) => For(id).SetMutedAsync(id, muted, cancellationToken);

    public Task PlayAsync(string id, string url, string contentType, string title, string? artist, CancellationToken cancellationToken) =>
        For(id).PlayAsync(id, url, contentType, title, artist, cancellationToken);

    public Task StopAsync(string id, CancellationToken cancellationToken) => For(id).StopAsync(id, cancellationToken);

    public bool SyncsItself(string id) => Find(id)?.SyncsItself(id) == true;

    public async Task<IReadOnlyList<CastResult>> PlayTogetherAsync(IReadOnlyList<string> ids, IReadOnlyCollection<string> playing, PlayRequest request, CancellationToken cancellationToken) =>
        [.. (await Task.WhenAll(ids.GroupBy(For).Select(system => system.Key.PlayTogetherAsync([.. system], playing, request, cancellationToken)))).SelectMany(results => results)];

    public Task StopTogetherAsync(IReadOnlyCollection<string> ids, string url, CancellationToken cancellationToken) =>
        Task.WhenAll(ids.GroupBy(For).Select(system => system.Key.StopTogetherAsync([.. system], url, cancellationToken)));

    private ISpeakers? Find(string id) => systems.FirstOrDefault(system => system.List().Any(speaker => speaker.Id == id));

    private ISpeakers For(string id) => Find(id) ?? throw SpeakerStore.Unknown();
}

/// <summary>The speakers a system found, remembered in a JSON file so a restart doesn't need a new scan.</summary>
public sealed class SpeakerStore(string path)
{
    private readonly Lock gate = new();
    private Dictionary<string, Speaker>? speakers;

    public static SpeakerException Unknown() => new("That speaker is unknown. Scan for speakers first.");

    public IReadOnlyList<Speaker> List()
    {
        lock (gate)
        {
            return [.. Load().Values.OrderBy(speaker => speaker.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    public Speaker Get(string id)
    {
        lock (gate)
        {
            return Load().GetValueOrDefault(id) ?? throw Unknown();
        }
    }

    /// <summary>Adds or updates speakers, and forgets the ones in <paramref name="gone"/>.</summary>
    public void Update(IEnumerable<Speaker> found, IEnumerable<string>? gone = null)
    {
        lock (gate)
        {
            var known = Load();
            foreach (var speaker in found)
            {
                known[speaker.Id] = speaker;
            }

            foreach (var id in gone ?? [])
            {
                known.Remove(id);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(known.Values));
        }
    }

    private Dictionary<string, Speaker> Load()
    {
        if (speakers is null)
        {
            try
            {
                speakers = File.Exists(path)
                    ? (JsonSerializer.Deserialize<List<Speaker>>(File.ReadAllText(path)) ?? []).ToDictionary(speaker => speaker.Id)
                    : [];
            }
            catch (JsonException)
            {
                speakers = [];
            }
        }

        return speakers;
    }
}

public static class LocalNetwork
{
    /// <summary>This PC's IPv4 addresses, one for each network a search for speakers goes out on.</summary>
    public static IEnumerable<IPAddress> Addresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
        .Select(unicast => unicast.Address)
        .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address) && !address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
        .Distinct();
}
