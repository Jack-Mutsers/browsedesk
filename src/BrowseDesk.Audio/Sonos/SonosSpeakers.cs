namespace BrowseDesk.Audio.Sonos;

/// <summary>
/// Sonos speakers. Sonos plays in groups: one speaker, the coordinator, gets the stream and the others follow it in sync.
/// To callers there are only speakers: ones that play the same stream together are grouped, and one that stops or gets
/// something else leaves its group first, so the rest plays on. A group is left as it is when all of it stops.
/// </summary>
public sealed class SonosSpeakers(SonosClient client, string storePath, Func<TimeSpan, CancellationToken, Task<IReadOnlyList<string>>> search) : ISpeakers
{
    /// <summary>How long a speaker may take to start before it counts as started anyway.</summary>
    private static readonly TimeSpan StartTime = TimeSpan.FromSeconds(6);

    private readonly SpeakerStore store = new(storePath);

    public IReadOnlyList<Speaker> List() => store.List();

    public async Task<IReadOnlyList<Speaker>> ScanAsync(CancellationToken cancellationToken)
    {
        // The known speakers are asked too: they answer where a network doesn't pass a search on.
        var hosts = (await search(TimeSpan.FromSeconds(3), cancellationToken)).Union(store.List().Select(speaker => speaker.Host)).ToList();
        var members = (await Task.WhenAll(hosts.Select(host => TryGroupsAsync(host, cancellationToken))))
            .SelectMany(groups => groups).SelectMany(group => group.Members).DistinctBy(member => member.Id).ToList();
        var known = store.List().ToDictionary(speaker => speaker.Id);
        var found = await Task.WhenAll(members.Where(member => !member.Hidden).Select(async member =>
            new Speaker(member.Id, member.Name, await client.ModelAsync(member.Host, cancellationToken) ?? known.GetValueOrDefault(member.Id)?.Model ?? "Sonos", member.Host, SonosClient.Port)
            {
                Brand = SpeakerBrand.Sonos,
            }));
        if (members.Count > 0)
        {
            // One that became the second half of a stereo pair is no speaker of its own any more.
            store.Update(found, gone: members.Where(member => member.Hidden).Select(member => member.Id));
        }

        return List();
    }

    public async Task<SpeakerStatus> StatusAsync(string id, CancellationToken cancellationToken)
    {
        var (member, group, _) = await FindAsync(id, cancellationToken);
        var volume = client.VolumeAsync(member.Host, cancellationToken);
        var muted = client.MutedAsync(member.Host, cancellationToken);
        var playback = client.PlaybackAsync(group.Coordinator.Host, cancellationToken);
        await Task.WhenAll(volume, muted, playback);
        var (level, now) = (volume.Result / 100.0, playback.Result);

        return now.IsActive
            ? new SpeakerStatus(level, muted.Result, now.Source, now.Source, now.State == "PAUSED_PLAYBACK" ? "PAUSED" : now.State, now.Title, now.Artist, SonosUri.ToWeb(now.Uri))
            : new SpeakerStatus(level, muted.Result, null, null, null, null, null, null);
    }

    public Task<IReadOnlyList<string>> MembersAsync(string groupId, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>The speaker's own volume, also when it plays in a group.</summary>
    public async Task SetVolumeAsync(string id, double level, CancellationToken cancellationToken) =>
        await client.SetVolumeAsync((await FindAsync(id, cancellationToken)).Member.Host, (int)Math.Round(level * 100), cancellationToken);

    public async Task SetMutedAsync(string id, bool muted, CancellationToken cancellationToken) =>
        await client.SetMutedAsync((await FindAsync(id, cancellationToken)).Member.Host, muted, cancellationToken);

    public async Task PlayAsync(string id, string url, string contentType, string title, string? artist, CancellationToken cancellationToken)
    {
        var result = (await PlayTogetherAsync([id], [], new PlayRequest(url, contentType, title, artist), cancellationToken)).Single();
        if (!result.Ok)
        {
            throw new SonosException(result.Message!);
        }
    }

    public async Task StopAsync(string id, CancellationToken cancellationToken)
    {
        var (member, group, _) = await FindAsync(id, cancellationToken);
        if (group.VisibleIds.Any(other => other != id))
        {
            await client.LeaveAsync(member.Host, cancellationToken);
        }
        else
        {
            await client.StopAsync(group.Coordinator.Host, cancellationToken);
        }
    }

    public bool SyncsItself(string id) => true;

    public async Task<IReadOnlyList<CastResult>> PlayTogetherAsync(IReadOnlyList<string> ids, IReadOnlyCollection<string> playing, PlayRequest request, CancellationToken cancellationToken)
    {
        var results = new Dictionary<string, CastResult>();
        while (ids.FirstOrDefault(id => !results.ContainsKey(id)) is { } first)
        {
            List<string> wanted = [first];
            try
            {
                // Old (S1) and new (S2) speakers are separate households, which can't play in one group.
                var household = (await FindAsync(first, cancellationToken)).Household;
                var here = household.SelectMany(group => group.VisibleIds).ToHashSet();
                wanted = [.. ids.Where(id => !results.ContainsKey(id) && (id == first || here.Contains(id)))];
                foreach (var result in await PlayInHouseholdAsync(household, wanted, playing, request, cancellationToken))
                {
                    results[result.Id] = result;
                }
            }
            catch (SpeakerException exception)
            {
                foreach (var id in wanted)
                {
                    results[id] = new CastResult(id, false, exception.Message);
                }
            }
        }

        return [.. ids.Select(id => results[id])];
    }

    public async Task StopTogetherAsync(IReadOnlyCollection<string> ids, string url, CancellationToken cancellationToken)
    {
        var left = ids.ToHashSet();
        while (left.FirstOrDefault() is { } first)
        {
            left.Remove(first);
            try
            {
                foreach (var group in (await FindAsync(first, cancellationToken)).Household)
                {
                    var stopping = group.VisibleIds.Where(id => id == first || left.Contains(id)).ToList();
                    left.ExceptWith(stopping);

                    // Whoever plays something else on it by now keeps that.
                    if (stopping.Count == 0 || !await PlaysAsync(group, url, cancellationToken))
                    {
                        continue;
                    }

                    if (group.VisibleIds.All(stopping.Contains))
                    {
                        await client.StopAsync(group.Coordinator.Host, cancellationToken);
                        continue;
                    }

                    // One after the other: each may hand the group over to the next coordinator.
                    foreach (var id in stopping)
                    {
                        await client.LeaveAsync(group.Members.First(member => member.Id == id).Host, cancellationToken);
                    }
                }
            }
            catch (SpeakerException)
            {
                // One that can't be reached shouldn't keep the others playing.
            }
        }
    }

    private async Task<IReadOnlyList<CastResult>> PlayInHouseholdAsync(IReadOnlyList<SonosGroup> household, List<string> wanted, IReadOnlyCollection<string> playing, PlayRequest request, CancellationToken cancellationToken)
    {
        // A group that plays it already goes on without a break, and the others join it.
        SonosGroup? leading = null;
        foreach (var group in household.Where(group => group.VisibleIds.Any(id => playing.Contains(id) || wanted.Contains(id))))
        {
            if (await PlaysAsync(group, request.Url, cancellationToken, really: true))
            {
                leading = group;
                break;
            }
        }

        var plays = leading is not null;
        leading ??= household.Where(group => group.VisibleIds.All(wanted.Contains)).MaxBy(group => group.VisibleIds.Count());
        SonosMember leader;
        if (leading is not null)
        {
            leader = leading.Coordinator;
        }
        else
        {
            // They are all grouped with speakers that were not asked for: those keep what they play.
            leader = Member(wanted[0]);
            await client.LeaveAsync(leader.Host, cancellationToken);
        }

        if (!plays)
        {
            await client.LoadAsync(leader.Host, request, cancellationToken);
        }

        var results = await Task.WhenAll(wanted.Select(async id =>
        {
            try
            {
                if (id != leader.Id && leading?.VisibleIds.Contains(id) != true)
                {
                    var member = Member(id);
                    if (household.First(group => group.Members.Contains(member)).VisibleIds.Any(other => !wanted.Contains(other)))
                    {
                        await client.LeaveAsync(member.Host, cancellationToken);
                    }

                    await client.JoinAsync(member.Host, leader.Id, cancellationToken);
                }

                return new CastResult(id, true, null);
            }
            catch (SpeakerException exception)
            {
                return new CastResult(id, false, exception.Message);
            }
        }));

        if (!plays)
        {
            await StartAsync(leader, request.Url, cancellationToken);
        }

        return results;

        SonosMember Member(string id) => household.SelectMany(group => group.Members).First(member => member.Id == id);
    }

    /// <summary>A stream that can't be opened makes a speaker refuse to play, or accept it and stop right after.</summary>
    private async Task StartAsync(SonosMember leader, string url, CancellationToken cancellationToken)
    {
        try
        {
            await client.PlayAsync(leader.Host, cancellationToken);
        }
        catch (SonosException exception) when (exception.Code is not null)
        {
            throw CouldNotOpen();
        }

        for (var clock = System.Diagnostics.Stopwatch.StartNew(); clock.Elapsed < StartTime;)
        {
            var state = await client.StateAsync(leader.Host, cancellationToken);
            if (state == "PLAYING")
            {
                return;
            }

            if (state == "STOPPED" && clock.Elapsed > TimeSpan.FromSeconds(1))
            {
                throw CouldNotOpen();
            }

            await Task.Delay(250, cancellationToken);
        }

        SonosException CouldNotOpen() => new(Uri.TryCreate(url, UriKind.Absolute, out var address) && address.AbsolutePath.StartsWith("/listen/", StringComparison.Ordinal)
            ? $"{leader.Name} could not get the sound from this PC. Allow BrowseDesk in Windows Firewall for the network you are on."
            : $"{leader.Name} could not open this stream.");
    }

    /// <param name="really">Only when it sounds now, not while it is still connecting.</param>
    private async Task<bool> PlaysAsync(SonosGroup group, string url, CancellationToken cancellationToken, bool really = false)
    {
        var playback = await client.PlaybackAsync(group.Coordinator.Host, cancellationToken);

        return (really ? playback.State == "PLAYING" : playback.IsActive) && SonosUri.ToWeb(playback.Uri) == url;
    }

    /// <summary>
    /// The speaker with its group and household as they are now. The router can give a speaker another address: then the
    /// other known speakers tell where it is.
    /// </summary>
    private async Task<(SonosMember Member, SonosGroup Group, IReadOnlyList<SonosGroup> Household)> FindAsync(string id, CancellationToken cancellationToken)
    {
        var speaker = store.Get(id);
        var household = await TryGroupsAsync(speaker.Host, cancellationToken);
        if (!Has(household))
        {
            var others = store.List().Select(other => other.Host).Where(host => host != speaker.Host).Distinct();
            household = (await Task.WhenAll(others.Select(host => TryGroupsAsync(host, cancellationToken)))).FirstOrDefault(Has)
                ?? throw new SonosException($"{speaker.Name} does not answer. Is it on, and on this network?");
        }

        var group = household.First(each => each.Members.Any(member => member.Id == id));
        var found = group.Members.First(member => member.Id == id);
        if (found.Host != speaker.Host)
        {
            store.Update([speaker with { Host = found.Host }]);
        }

        return (found, group, household);

        bool Has(IReadOnlyList<SonosGroup> groups) => groups.Any(each => each.Members.Any(member => member.Id == id));
    }

    private async Task<IReadOnlyList<SonosGroup>> TryGroupsAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            return await client.GroupsAsync(host, cancellationToken);
        }
        catch (SpeakerException)
        {
            return [];
        }
    }
}
