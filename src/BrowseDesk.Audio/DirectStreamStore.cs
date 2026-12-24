using System.Text.Json;

namespace BrowseDesk.Audio;

/// <summary>A station that speakers play by themselves, with the group each speaker plays it through (null: by itself).</summary>
public sealed record SavedDirectStream(string Name, string Url, string? Title, string? Artist, Dictionary<string, string?> Speakers);

/// <summary>
/// Keeps the direct streams in a file: the speakers play such a station on when BrowseDesk closes, so after the next
/// start BrowseDesk must still know them, to be able to stop them.
/// </summary>
public sealed class DirectStreamStore(StreamHub hub, SpeakerPlayback playback, AudioEngineOptions options)
{
    private readonly Lock gate = new();
    private bool restored = options.DirectStreamsPath is null;
    private string saved = string.Empty;

    /// <summary>Writes the file when something changed. Does nothing until the streams of last time are restored.</summary>
    public void Save()
    {
        lock (gate)
        {
            if (options.DirectStreamsPath is not { } path || !restored)
            {
                return;
            }

            var json = JsonSerializer.Serialize(hub.Streams.Where(stream => stream.ExternalUrl is not null && !stream.Speakers.IsEmpty)
                .Select(stream => new SavedDirectStream(stream.Name, stream.ExternalUrl!, stream.Title, stream.Artist, new(stream.Speakers))));
            if (json == saved)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, json);
                saved = json;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Only a convenience after a restart: never a reason to fail a cast.
            }
        }
    }

    /// <summary>Picks up the stations that speakers still play from before BrowseDesk closed.</summary>
    public async Task RestoreAsync()
    {
        if (options.DirectStreamsPath is not { } path)
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                await playback.RestoreAsync(JsonSerializer.Deserialize<List<SavedDirectStream>>(await File.ReadAllTextAsync(path)) ?? []);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        finally
        {
            lock (gate)
            {
                restored = true;
            }

            Save();
        }
    }
}
