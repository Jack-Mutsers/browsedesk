namespace BrowseDesk.Audio.Cast;

/// <summary>Google speakers over the Cast protocol.</summary>
public sealed class SpeakerService(ICastConnector connector, string storePath, Func<TimeSpan, CancellationToken, Task<IReadOnlyList<Speaker>>> discover) : ISpeakers
{
    private readonly SpeakerStore store = new(storePath);

    public IReadOnlyList<Speaker> List() => store.List();

    public async Task<IReadOnlyList<Speaker>> ScanAsync(CancellationToken cancellationToken)
    {
        store.Update(await discover(TimeSpan.FromSeconds(3), cancellationToken));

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
        var speaker = store.Get(id);
        await using var client = await CastClient.ConnectAsync(connector, speaker.Host, speaker.Port, cancellationToken);

        return await action(client, cancellationToken);
    }
}
