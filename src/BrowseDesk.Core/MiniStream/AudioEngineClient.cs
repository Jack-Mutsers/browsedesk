using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BrowseDesk.Core.MiniStream;

public sealed record Speaker(string Id, string Name, string Model, string Host, int Port, string? StreamId, string Brand = Outputs.OutputTypes.Google);

public sealed record SpeakerStatus(double Volume, bool Muted, string? AppId, string? AppName, string? MediaState, string? MediaTitle, string? MediaArtist, string? MediaUrl);

public sealed record EngineStream(string Id, string Name, string? Title, string? Artist, string Url, string? IngestUrl, int Listeners, string[]? Speakers, string[]? LocalOutputs = null);

/// <summary>An app with sound on this PC (the root of its process tree).</summary>
public sealed record AudioApp(int ProcessId, string Name, string Title, bool Playing, string? OutputId);

/// <summary>A Windows playback device: speakers, headphones, a Bluetooth speaker.</summary>
public sealed record AudioOutput(string Id, string Name, bool IsBluetooth, bool Connected, bool IsDefault);

public sealed record CastResult(string Id, bool Ok, string? Message);

public class AudioEngineException(string message) : Exception(message);

/// <summary>
/// Client for BrowseDesk's own audio engine (BrowseDesk.Audio), which finds the speakers, plays streams on them and turns
/// a tab's sound into a stream. It only listens on 127.0.0.1 and wants the key of this run in the X-BrowseDesk header.
/// </summary>
public sealed class AudioEngineClient(HttpClient http)
{
    public const string KeyHeader = "X-BrowseDesk";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static AudioEngineClient Create(string address, string key)
    {
        var http = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Add(KeyHeader, key);

        return new AudioEngineClient(http);
    }

    public async Task<bool> IsRunningAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await SendAsync<JsonElement>(HttpMethod.Get, "/status", null, cancellationToken);
            return true;
        }
        catch (AudioEngineException)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<EngineStream>> StreamsAsync(CancellationToken cancellationToken = default) =>
        (await SendAsync<StatusResponse>(HttpMethod.Get, "/status", null, cancellationToken)).Streams;

    public Task<Speaker[]> SpeakersAsync(CancellationToken cancellationToken = default) =>
        SendAsync<Speaker[]>(HttpMethod.Get, "/speakers", null, cancellationToken);

    public Task<Speaker[]> ScanAsync(CancellationToken cancellationToken = default) =>
        SendAsync<Speaker[]>(HttpMethod.Post, "/speakers/scan", null, cancellationToken);

    public Task<SpeakerStatus> SpeakerStatusAsync(string id, CancellationToken cancellationToken = default) =>
        SendAsync<SpeakerStatus>(HttpMethod.Get, $"/speakers/{Uri.EscapeDataString(id)}/status", null, cancellationToken);

    public Task<SpeakerStatus> SetVolumeAsync(string id, double? level, bool? muted, CancellationToken cancellationToken = default) =>
        SendAsync<SpeakerStatus>(HttpMethod.Post, $"/speakers/{Uri.EscapeDataString(id)}/volume", new { level, muted }, cancellationToken);

    public Task StopSpeakerAsync(string id, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement?>(HttpMethod.Post, $"/speakers/{Uri.EscapeDataString(id)}/stop", null, cancellationToken);

    public Task<EngineStream> StartIngestAsync(string name, string? artist, int sampleRate, int channels, CancellationToken cancellationToken = default) =>
        SendAsync<EngineStream>(HttpMethod.Post, "/ingest", new { name, artist, sampleRate, channels }, cancellationToken);

    public Task<AudioApp[]> AppsAsync(CancellationToken cancellationToken = default) =>
        SendAsync<AudioApp[]>(HttpMethod.Get, "/apps", null, cancellationToken);

    public Task<AudioOutput[]> OutputsAsync(CancellationToken cancellationToken = default) =>
        SendAsync<AudioOutput[]>(HttpMethod.Get, "/outputs", null, cancellationToken);

    /// <summary>Sends an app's sound to an output (as in the Windows volume mixer); null: back to the Windows default.</summary>
    public Task RouteAppAsync(int processId, string? outputId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, $"/apps/{processId}/route", new RouteBody(outputId), cancellationToken);

    /// <summary>Asks Windows to connect a paired Bluetooth speaker.</summary>
    public Task ConnectOutputAsync(string outputId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement>(HttpMethod.Post, "/outputs/connect", new { outputId }, cancellationToken);

    /// <summary>A stream of an app's sound (captured by Windows), to cast to speakers.</summary>
    public Task<EngineStream> StartAppStreamAsync(int processId, CancellationToken cancellationToken = default) =>
        SendAsync<EngineStream>(HttpMethod.Post, "/streams", new { processId }, cancellationToken);

    /// <summary>Plays a tab stream on an output of this PC as well (a Bluetooth speaker, headphones).</summary>
    public Task<EngineStream> PlayLocalAsync(string streamId, string outputId, CancellationToken cancellationToken = default) =>
        SendAsync<EngineStream>(HttpMethod.Post, $"/streams/{Uri.EscapeDataString(streamId)}/local", new { outputId }, cancellationToken);

    public Task<EngineStream> StopLocalAsync(string streamId, string outputId, CancellationToken cancellationToken = default) =>
        SendAsync<EngineStream>(HttpMethod.Delete, $"/streams/{Uri.EscapeDataString(streamId)}/local/{Uri.EscapeDataString(outputId)}", null, cancellationToken);

    /// <summary>A direct stream: the speakers play <paramref name="url"/> themselves (a station that can't be captured).</summary>
    public Task<EngineStream> StartDirectAsync(string url, string name, string? artist, CancellationToken cancellationToken = default) =>
        SendAsync<EngineStream>(HttpMethod.Post, "/streams/url", new { url, name, artist }, cancellationToken);

    public async Task<IReadOnlyList<CastResult>> CastAsync(string streamId, IEnumerable<string> speakerIds, CancellationToken cancellationToken = default) =>
        (await SendAsync<CastResponse>(HttpMethod.Post, $"/streams/{Uri.EscapeDataString(streamId)}/cast", new { speakerIds = speakerIds.ToArray() }, cancellationToken)).Results;

    public Task StopStreamAsync(string streamId, CancellationToken cancellationToken = default) =>
        SendAsync<JsonElement?>(HttpMethod.Delete, $"/streams/{Uri.EscapeDataString(streamId)}", null, cancellationToken);

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw new AudioEngineException("The audio engine of BrowseDesk is not running.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AudioEngineException("The audio engine did not answer in time.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                string? message = null;
                try
                {
                    message = (await response.Content.ReadFromJsonAsync<ErrorResponse>(Json, cancellationToken)).Message;
                }
                catch (Exception exception) when (exception is JsonException or NotSupportedException)
                {
                }

                throw new AudioEngineException(message ?? $"The audio engine answered {(int)response.StatusCode}.");
            }

            if (response.StatusCode == System.Net.HttpStatusCode.NoContent)
            {
                return default!;
            }

            return (await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken))!;
        }
    }

    private sealed record StatusResponse(EngineStream[] Streams);

    // Written with OutputId even when null: null routes the app back to the Windows default.
    private sealed record RouteBody([property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? OutputId);

    private sealed record CastResponse(CastResult[] Results);

    private readonly record struct ErrorResponse(string? Message);
}
