using System.Text.Json;

namespace BrowseDesk.Audio.Cast;

/// <summary>The speakers the engine knows and what it can do with them, so the HTTP API can be tested with a fake.</summary>
public interface ISpeakers
{
    IReadOnlyList<Speaker> List();

    /// <summary>Searches the network; found speakers are added or updated, known ones are kept.</summary>
    Task<IReadOnlyList<Speaker>> ScanAsync(CancellationToken cancellationToken);

    Task<SpeakerStatus> StatusAsync(string id, CancellationToken cancellationToken);

    /// <summary>The ids of the speakers in a group.</summary>
    Task<IReadOnlyList<string>> MembersAsync(string groupId, CancellationToken cancellationToken);

    Task SetVolumeAsync(string id, double level, CancellationToken cancellationToken);

    Task SetMutedAsync(string id, bool muted, CancellationToken cancellationToken);

    Task PlayAsync(string id, string url, string contentType, string title, string? artist, CancellationToken cancellationToken);

    Task StopAsync(string id, CancellationToken cancellationToken);
}

/// <summary>Speakers over the Cast protocol, remembered in a JSON file so a restart doesn't need a new scan.</summary>
public sealed class SpeakerService(ICastConnector connector, string storePath, Func<TimeSpan, CancellationToken, Task<IReadOnlyList<Speaker>>> discover) : ISpeakers
{
    private readonly Lock gate = new();
    private Dictionary<string, Speaker>? speakers;

    public IReadOnlyList<Speaker> List()
    {
        lock (gate)
        {
            return [.. Load().Values.OrderBy(speaker => speaker.Name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    public async Task<IReadOnlyList<Speaker>> ScanAsync(CancellationToken cancellationToken)
    {
        var found = await discover(TimeSpan.FromSeconds(3), cancellationToken);

        lock (gate)
        {
            var known = Load();
            foreach (var speaker in found)
            {
                known[speaker.Id] = speaker;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(storePath)!);
            File.WriteAllText(storePath, JsonSerializer.Serialize(known.Values));
        }

        return List();
    }

    public Task<SpeakerStatus> StatusAsync(string id, CancellationToken cancellationToken) =>
        WithClient(id, (client, token) => client.StatusAsync(token), cancellationToken);

    public Task<IReadOnlyList<string>> MembersAsync(string groupId, CancellationToken cancellationToken) =>
        WithClient(groupId, (client, token) => client.MembersAsync(token), cancellationToken);

    public Task SetVolumeAsync(string id, double level, CancellationToken cancellationToken) =>
        WithClient(id, async (client, token) => { await client.SetVolumeAsync(level, token); return true; }, cancellationToken);

    public Task SetMutedAsync(string id, bool muted, CancellationToken cancellationToken) =>
        WithClient(id, async (client, token) => { await client.SetMutedAsync(muted, token); return true; }, cancellationToken);

    public Task PlayAsync(string id, string url, string contentType, string title, string? artist, CancellationToken cancellationToken) =>
        WithClient(id, async (client, token) => { await client.PlayAsync(url, contentType, title, artist, token); return true; }, cancellationToken);

    public Task StopAsync(string id, CancellationToken cancellationToken) =>
        WithClient(id, async (client, token) => { await client.StopAsync(token); return true; }, cancellationToken);

    private async Task<T> WithClient<T>(string id, Func<CastClient, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        Speaker? speaker;
        lock (gate)
        {
            speaker = Load().GetValueOrDefault(id);
        }

        if (speaker is null)
        {
            throw new CastException("That speaker is unknown. Scan for speakers first.");
        }

        await using var client = await CastClient.ConnectAsync(connector, speaker.Host, speaker.Port, cancellationToken);

        return await action(client, cancellationToken);
    }

    private Dictionary<string, Speaker> Load()
    {
        if (speakers is null)
        {
            try
            {
                speakers = File.Exists(storePath)
                    ? (JsonSerializer.Deserialize<List<Speaker>>(File.ReadAllText(storePath)) ?? []).ToDictionary(speaker => speaker.Id)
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
