using BrowseDesk.Audio.Cast;

namespace BrowseDesk.Audio;

/// <summary>
/// The speaker part of the API: scan, status, volume, and casting streams to one or more speakers.
/// </summary>
public static class SpeakerEndpoints
{
    public static void MapSpeakers(this WebApplication app, AudioEngineOptions options)
    {
        app.MapGet("/speakers", (ISpeakers speakers, StreamHub hub) => speakers.List().Select(speaker => Describe(speaker, hub)));

        app.MapPost("/speakers/scan", async (ISpeakers speakers, StreamHub hub, CancellationToken cancellationToken) =>
            (await speakers.ScanAsync(cancellationToken)).Select(speaker => Describe(speaker, hub)));

        app.MapGet("/speakers/{id}/status", (string id, SpeakerPlayback playback, CancellationToken cancellationToken) =>
            playback.StatusAsync(id, cancellationToken));

        app.MapPost("/speakers/{id}/volume", async (string id, VolumeRequest request, ISpeakers speakers, CancellationToken cancellationToken) =>
        {
            if (request.Level is { } level)
            {
                await speakers.SetVolumeAsync(id, level, cancellationToken);
            }

            if (request.Muted is { } muted)
            {
                await speakers.SetMutedAsync(id, muted, cancellationToken);
            }

            return await speakers.StatusAsync(id, cancellationToken);
        });

        // Disconnecting a speaker stops it; a tab stream nobody plays any more ends, so the tab gets its sound back.
        app.MapPost("/speakers/{id}/stop", async (string id, SpeakerPlayback playback, CancellationToken cancellationToken) =>
        {
            await playback.StopAsync(id, cancellationToken);

            return Results.NoContent();
        });

        app.MapPost("/streams/{id}/cast", async (string id, CastRequest request, SpeakerPlayback playback, StreamHub hub, CancellationToken cancellationToken) =>
        {
            var stream = hub.Find(id);
            if (stream is null)
            {
                return Results.NotFound(new { message = "That stream has stopped." });
            }

            var results = await playback.CastAsync(stream, request.SpeakerIds, cancellationToken);

            return Results.Ok(new { stream = AudioApi.Describe(stream, options), results });
        });
    }

    private static object Describe(Speaker speaker, StreamHub hub) => new
    {
        speaker.Id,
        speaker.Name,
        speaker.Model,
        speaker.Host,
        speaker.Port,
        streamId = hub.Streams.FirstOrDefault(stream => stream.Speakers.ContainsKey(speaker.Id))?.Id,
    };

    public sealed record VolumeRequest(double? Level, bool? Muted);

    public sealed record CastRequest(string[] SpeakerIds);
}
