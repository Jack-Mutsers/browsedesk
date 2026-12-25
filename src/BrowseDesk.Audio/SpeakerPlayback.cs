namespace BrowseDesk.Audio;

public sealed record CastResult(string Id, bool Ok, string? Message);

/// <summary>
/// Plays streams on speakers and keeps track of what plays where. Speakers that each fetch a stream themselves run apart
/// from each other (every one has its own connection, buffer and clock), so when a cast covers all members of a Google
/// speaker group, the group plays it instead: Google keeps its members in sync. To callers nothing changes; they keep
/// talking about the members. As soon as one member gets something else or stops, the group is taken apart and the
/// others play on by themselves. Sonos speakers stay out of this: they keep themselves in sync
/// (<see cref="ISpeakers.SyncsItself"/>).
/// </summary>
public sealed class SpeakerPlayback(ISpeakers speakers, StreamHub hub, AudioEngineOptions options)
{
    private static readonly TimeSpan GroupAnswerTime = TimeSpan.FromSeconds(3);

    // One change at a time: taking a group apart and starting it again must not cross each other. Once it has begun a
    // change is finished, also when the caller gives up waiting (every step has its own time limit).
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, IReadOnlyList<string>> membersOf = [];

    public async Task<IReadOnlyList<CastResult>> CastAsync(AudioStream stream, IEnumerable<string> speakerIds, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var asked = speakerIds.Distinct().ToList();
            var together = PlayTogetherAsync(stream, [.. asked.Where(speakers.SyncsItself)]);
            var requested = asked.Where(id => !speakers.SyncsItself(id)).ToList();
            var groups = await ChooseGroupsAsync(requested);
            var taken = requested.Concat(groups.SelectMany(group => membersOf.GetValueOrDefault(group, []))).ToHashSet();

            foreach (var group in GroupsInUse().Where(group => !groups.Contains(group) && MembersInUse(group).Any(taken.Contains)).ToList())
            {
                await SplitAsync(group, taken, keep: stream);
            }

            var results = new Dictionary<string, CastResult>();
            foreach (var group in groups)
            {
                await CastToGroupAsync(stream, group, requested, results);
            }

            // The rest, and the members of a group that could not play it.
            await Task.WhenAll(requested.Where(id => !results.ContainsKey(id)).ToList().Select(async id =>
            {
                var result = await PlayAsync(stream, id);
                if (result.Ok)
                {
                    stream.Speakers[id] = null;
                    LetGo([id], except: stream);
                }

                lock (results)
                {
                    results[id] = result;
                }
            }));

            foreach (var result in await together)
            {
                results[result.Id] = result;
            }

            return [.. asked.Select(id => results[id])];
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Stops one speaker. When it plays in a group, the other members play on.</summary>
    public async Task StopAsync(string id, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var group in GroupsInUse().Where(group => group != id && MembersInUse(group).Contains(id)).ToList())
            {
                await SplitAsync(group, [id]);
            }

            await speakers.StopAsync(id, CancellationToken.None);
            LetGo([id, .. GroupsInUse().Contains(id) ? MembersInUse(id) : []]);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Stops every speaker of a stream, best effort: one that can't be reached shouldn't keep the others playing.</summary>
    public async Task StopAllAsync(AudioStream stream, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var playing = stream.Speakers.Select(speaker => speaker.Value ?? speaker.Key).Distinct().ToLookup(speakers.SyncsItself);
            await Task.WhenAll([.. playing[false].Select(TryStopAsync), TryStopTogetherAsync(stream, [.. playing[true]])]);
            stream.Speakers.Clear();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A WAV stream reached its length (after hours): the speakers play it again, as soon as they have stopped.</summary>
    public async Task PlayAgainAsync(AudioStream stream)
    {
        try
        {
            await Task.Delay(1500, stream.Stopped);
            await CastAsync(stream, [.. stream.Speakers.Keys.Where(speakers.SyncsItself)], stream.Stopped);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Knows the stations again that speakers kept playing while BrowseDesk was closed. A speaker that plays something else
    /// by now is left out; one that doesn't answer stays, it may just be slow to come back on the network.
    /// </summary>
    public async Task RestoreAsync(IEnumerable<SavedDirectStream> saved)
    {
        await gate.WaitAsync();
        try
        {
            foreach (var before in saved.Where(each => DirectStream.IsPlayable(each.Url)))
            {
                var playing = await Task.WhenAll(before.Speakers.Select(async speaker =>
                {
                    try
                    {
                        return (Speaker: speaker, Plays: (await speakers.StatusAsync(speaker.Value ?? speaker.Key, CancellationToken.None)).MediaUrl == before.Url);
                    }
                    catch (SpeakerException)
                    {
                        return (Speaker: speaker, Plays: true);
                    }
                }));
                if (!playing.Any(each => each.Plays))
                {
                    continue;
                }

                var stream = hub.StartDirect(before.Name, before.Url);
                (stream.Title, stream.Artist) = (before.Title, before.Artist);
                foreach (var each in playing.Where(each => each.Plays))
                {
                    stream.Speakers[each.Speaker.Key] = each.Speaker.Value;
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A speaker's status. One that plays in a group has its own volume, but it is the group that knows what plays.</summary>
    public async Task<SpeakerStatus> StatusAsync(string id, CancellationToken cancellationToken)
    {
        var own = await speakers.StatusAsync(id, cancellationToken);
        var group = hub.Streams.Select(stream => stream.Speakers.GetValueOrDefault(id)).FirstOrDefault(via => via is not null);
        if (group is null || own.MediaUrl is not null)
        {
            return own;
        }

        try
        {
            return await speakers.StatusAsync(group, cancellationToken) with { Volume = own.Volume, Muted = own.Muted };
        }
        catch (SpeakerException)
        {
            return own;
        }
    }

    /// <summary>Plays on speakers that keep themselves in sync; ones that play the stream already are joined, not started over.</summary>
    private async Task<IReadOnlyList<CastResult>> PlayTogetherAsync(AudioStream stream, IReadOnlyList<string> ids)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        IReadOnlyList<CastResult> results;
        try
        {
            results = await speakers.PlayTogetherAsync(ids, [.. stream.Speakers.Keys.Where(speakers.SyncsItself)],
                new PlayRequest(stream.UrlForSonos(options), stream.HasWav ? WavStream.ContentType : stream.ContentType, stream.Title ?? stream.Name, stream.Artist) { IsLiveWav = stream.HasWav },
                CancellationToken.None);
        }
        catch (SpeakerException exception)
        {
            return [.. ids.Select(id => new CastResult(id, false, exception.Message))];
        }

        var playing = results.Where(result => result.Ok).Select(result => result.Id).ToList();
        foreach (var id in playing)
        {
            stream.Speakers[id] = null;
        }

        LetGo(playing, except: stream);

        return results;
    }

    private async Task TryStopTogetherAsync(AudioStream stream, IReadOnlyCollection<string> ids)
    {
        try
        {
            if (ids.Count > 0)
            {
                await speakers.StopTogetherAsync(ids, stream.UrlForSonos(options), CancellationToken.None);
            }
        }
        catch (SpeakerException)
        {
        }
    }

    private async Task CastToGroupAsync(AudioStream stream, string group, List<string> requested, Dictionary<string, CastResult> results)
    {
        var members = membersOf.GetValueOrDefault(group, []);

        // A member that plays a stream on its own lets go first, so it can't keep playing next to the group.
        await Task.WhenAll(members.Where(member => hub.Streams.Any(each => each.Speakers.TryGetValue(member, out var via) && via is null)).ToList().Select(TryStopAsync));

        var result = await PlayAsync(stream, group);
        if (!result.Ok)
        {
            if (requested.Contains(group))
            {
                results[group] = result;
            }

            return;
        }

        LetGo([group, .. members], keep: stream);
        if (requested.Contains(group))
        {
            stream.Speakers[group] = null;
            results[group] = result;
        }

        foreach (var member in members.Where(requested.Contains))
        {
            stream.Speakers[member] = group;
            results[member] = new CastResult(member, true, null);
        }
    }

    /// <summary>Takes a playing group apart: the members that are not <paramref name="leaving"/> play its stream on by themselves.</summary>
    private async Task SplitAsync(string group, IReadOnlyCollection<string> leaving, AudioStream? keep = null)
    {
        foreach (var stream in hub.Streams.Where(stream => Uses(stream, group)))
        {
            var staying = MembersInUse(group).Where(member => !leaving.Contains(member)).ToList();
            LetGo([group, .. MembersInUse(group)], only: stream, keep: stream);

            // Whoever cast something else to the group, or to a member, since then keeps it.
            if (!await PlaysSomethingElseAsync(group, stream))
            {
                var free = await Task.WhenAll(staying.Select(async member => (Member: member, Free: !await PlaysSomethingElseAsync(member, stream))));
                await TryStopAsync(group);
                await Task.WhenAll(free.Where(each => each.Free).Select(async each =>
                {
                    if ((await PlayAsync(stream, each.Member)).Ok)
                    {
                        stream.Speakers[each.Member] = null;
                    }
                }));
            }

            if (stream != keep)
            {
                EndWhenUnused(stream);
            }
        }
    }

    /// <summary>The groups to play on: the ones asked for by name, and those whose members are all asked for (the largest first).</summary>
    private async Task<IReadOnlyList<string>> ChooseGroupsAsync(IReadOnlyList<string> requested)
    {
        var known = speakers.List();
        var chosen = known.Where(speaker => speaker.IsGroup && requested.Contains(speaker.Id)).Select(speaker => speaker.Id).ToList();
        await Task.WhenAll(chosen.ToList().Select(AskMembersAsync));

        var open = requested.Where(id => !chosen.Contains(id) && !chosen.Any(group => membersOf.GetValueOrDefault(group, []).Contains(id))).ToHashSet();
        if (open.Count < 2)
        {
            return chosen;
        }

        var (found, unanswered) = await MatchAsync();
        if (found.Count == 0 && unanswered)
        {
            // A group moves to another speaker or port now and then: look where it is now.
            try
            {
                await speakers.ScanAsync(CancellationToken.None);
                (found, _) = await MatchAsync();
            }
            catch (Exception exception) when (exception is SpeakerException or System.Net.Sockets.SocketException)
            {
            }
        }

        return [.. chosen, .. found];

        async Task<(List<string> Found, bool Unanswered)> MatchAsync()
        {
            var groups = speakers.List().Where(speaker => speaker.IsGroup && !chosen.Contains(speaker.Id)).Select(speaker => speaker.Id).ToList();
            var answered = await Task.WhenAll(groups.Select(AskMembersAsync));
            var left = open.ToHashSet();
            var matches = new List<string>();
            foreach (var group in groups.Where((_, index) => answered[index]).OrderByDescending(group => membersOf[group].Count))
            {
                if (membersOf[group].Count >= 2 && membersOf[group].All(left.Contains))
                {
                    matches.Add(group);
                    left.ExceptWith(membersOf[group]);
                }
            }

            return (matches, answered.Contains(false));
        }
    }

    /// <summary>Asks a group who is in it; false when it doesn't answer.</summary>
    private async Task<bool> AskMembersAsync(string group)
    {
        using var deadline = new CancellationTokenSource(GroupAnswerTime);
        try
        {
            var members = await speakers.MembersAsync(group, deadline.Token);
            lock (membersOf)
            {
                membersOf[group] = members;
            }

            return true;
        }
        catch (Exception exception) when (exception is SpeakerException or OperationCanceledException)
        {
            return false;
        }
    }

    private static bool Uses(AudioStream stream, string group) => stream.Speakers.ContainsKey(group) || stream.Speakers.Values.Contains(group);

    /// <summary>The groups that play one of our streams: for their members, or because the group itself was chosen.</summary>
    private IReadOnlyList<string> GroupsInUse()
    {
        var groups = speakers.List().Where(speaker => speaker.IsGroup).Select(speaker => speaker.Id).ToHashSet();

        return [.. hub.Streams.SelectMany(stream => stream.Speakers.Select(speaker => speaker.Value ?? speaker.Key)).Where(groups.Contains).Distinct()];
    }

    private IReadOnlyList<string> MembersInUse(string group) =>
        [.. membersOf.GetValueOrDefault(group, []).Union(hub.Streams.SelectMany(stream => stream.Speakers.Where(speaker => speaker.Value == group).Select(speaker => speaker.Key)))];

    private async Task<bool> PlaysSomethingElseAsync(string id, AudioStream stream)
    {
        try
        {
            return (await speakers.StatusAsync(id, CancellationToken.None)).MediaUrl is { } playing && playing != stream.UrlFor(options);
        }
        catch (SpeakerException)
        {
            return false;
        }
    }

    private async Task<CastResult> PlayAsync(AudioStream stream, string id)
    {
        try
        {
            await speakers.PlayAsync(id, stream.UrlFor(options), stream.ContentType, stream.Title ?? stream.Name, stream.Artist, CancellationToken.None);

            return new CastResult(id, true, null);
        }
        catch (SpeakerException exception)
        {
            return new CastResult(id, false, exception.Message);
        }
    }

    private async Task TryStopAsync(string id)
    {
        try
        {
            await speakers.StopAsync(id, CancellationToken.None);
        }
        catch (SpeakerException)
        {
        }
    }

    /// <summary>
    /// A speaker plays one stream: the one it played before lets go of it, so stopping that stream later doesn't stop the
    /// new one. A stream nobody plays any more ends, except <paramref name="keep"/>.
    /// </summary>
    private void LetGo(IReadOnlyCollection<string> ids, AudioStream? except = null, AudioStream? only = null, AudioStream? keep = null)
    {
        foreach (var stream in hub.Streams.Where(stream => stream != except && (only is null || stream == only)))
        {
            var removed = false;
            foreach (var id in ids)
            {
                removed |= stream.Speakers.TryRemove(id, out _);
            }

            if (removed && stream != keep)
            {
                EndWhenUnused(stream);
            }
        }
    }

    /// <summary>A tab stream nobody plays any more ends, so the tab gets its sound back; an app capture keeps running.</summary>
    private void EndWhenUnused(AudioStream stream)
    {
        if (stream.Speakers.IsEmpty && stream.LocalOutputs.IsEmpty && (stream.IngestToken is not null || stream.ExternalUrl is not null))
        {
            hub.Stop(stream.Id);
        }
    }
}

public static class StreamUrls
{
    /// <summary>The URL the speakers play: the station itself for a direct stream, otherwise the engine's own.</summary>
    public static string UrlFor(this AudioStream stream, AudioEngineOptions options) =>
        stream.ExternalUrl ?? $"{options.StreamBaseUrl()}/listen/{stream.Token}.mp3";

    /// <summary>Sonos plays a tab from its WAV stream: with MP3 it would be some five seconds behind the picture.</summary>
    public static string UrlForSonos(this AudioStream stream, AudioEngineOptions options) =>
        stream.HasWav ? $"{options.StreamBaseUrl()}/listen/{stream.Token}.wav" : stream.UrlFor(options);
}
