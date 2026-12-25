using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace BrowseDesk.Audio;

/// <summary>A running capture of one app, served as a live MP3 stream (a tab also as WAV) to any number of listeners.</summary>
public sealed class AudioStream
{
    private readonly ConcurrentDictionary<Guid, Channel<byte[]>> listeners = new();
    private readonly ConcurrentDictionary<Guid, Channel<byte[]>> wavListeners = new();

    internal AudioStream(string id, string token, int processId, string name)
    {
        Id = id;
        Token = token;
        ProcessId = processId;
        Name = name;
    }

    public string Id { get; }

    /// <summary>Random part of the stream URL, so only whoever got the URL (the speaker) can listen.</summary>
    public string Token { get; }

    /// <summary>The captured app's root process, or 0 for a browser tab fed through the ingest.</summary>
    public int ProcessId { get; }

    /// <summary>Token of the ingest WebSocket that feeds a tab stream; null for app captures.</summary>
    public string? IngestToken { get; init; }

    /// <summary>The encoder a tab stream's PCM goes into; null for app captures.</summary>
    public LiveMp3Encoder? Ingest { get; init; }

    public string Name { get; }

    /// <summary>
    /// A direct stream: the speakers play this URL themselves (a radio station a page plays from a server that
    /// doesn't allow capturing it). Null for streams the engine encodes.
    /// </summary>
    public string? ExternalUrl { get; init; }

    /// <summary>The content type the speakers are told: MP3 for the engine's own streams, guessed for a direct one.</summary>
    public string ContentType => ExternalUrl is null ? "audio/mpeg" : DirectStream.ContentTypeFor(ExternalUrl);

    /// <summary>The stream can be had as WAV too (<see cref="WavStream"/>), which Sonos plays with hardly any delay.</summary>
    public bool HasWav => WavStream.Supports(Ingest?.Format);

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;

    /// <summary>What plays in the stream now, as the tab reports it (a tab stream follows the next video).</summary>
    public string? Title { get; set; }

    public string? Artist { get; set; }

    /// <summary>The speakers (ids) the engine told to play this stream, with the group one plays it through (null: by itself).</summary>
    public ConcurrentDictionary<string, string?> Speakers { get; } = new();

    /// <summary>Windows outputs (Bluetooth speakers, headphones) that play a tab stream's sound, by output id.</summary>
    public ConcurrentDictionary<string, IAudioPlayer> LocalOutputs { get; } = new();

    /// <summary>A tab stream's PCM: into the MP3 encoder for the speakers, and to the local outputs.</summary>
    public void WritePcm(ReadOnlySpan<byte> pcm)
    {
        Ingest?.Write(pcm);
        foreach (var player in LocalOutputs.Values)
        {
            player.Write(pcm);
        }
    }

    /// <summary>Stops playing on a local output; false when it wasn't playing there.</summary>
    public bool StopLocal(string outputId)
    {
        if (!LocalOutputs.TryRemove(outputId, out var player))
        {
            return false;
        }

        player.Dispose();
        return true;
    }

    public int Listeners => listeners.Count + wavListeners.Count;

    internal CancellationTokenSource Cancellation { get; } = new();

    /// <summary>Cancelled when the stream stops.</summary>
    public CancellationToken Stopped => Cancellation.Token;

    /// <summary>Joins the stream; the reader completes when the stream stops or the listener is removed.</summary>
    public (ChannelReader<byte[]> Reader, Action Leave) Listen() => Join(listeners, 256);

    /// <summary>Joins the stream as PCM. After a network hiccup only the last second is still sent, so the delay doesn't grow.</summary>
    public (ChannelReader<byte[]> Reader, Action Leave) ListenToPcm() => Join(wavListeners, 50);

    /// <summary>A slow listener drops old chunks instead of holding up the capture.</summary>
    private static (ChannelReader<byte[]> Reader, Action Leave) Join(ConcurrentDictionary<Guid, Channel<byte[]>> listeners, int capacity)
    {
        var key = Guid.NewGuid();
        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.DropOldest });
        listeners[key] = channel;

        return (channel.Reader, () =>
        {
            if (listeners.TryRemove(key, out var removed))
            {
                removed.Writer.TryComplete();
            }
        });
    }

    internal void Publish(byte[] chunk) => Publish(listeners, chunk);

    internal void PublishPcm(byte[] pcm) => Publish(wavListeners, pcm);

    private static void Publish(ConcurrentDictionary<Guid, Channel<byte[]>> listeners, byte[] chunk)
    {
        foreach (var channel in listeners.Values)
        {
            channel.Writer.TryWrite(chunk);
        }
    }

    internal void Complete()
    {
        foreach (var channel in listeners.Values.Concat(wavListeners.Values))
        {
            channel.Writer.TryComplete();
        }

        listeners.Clear();
        wavListeners.Clear();
        foreach (var outputId in LocalOutputs.Keys)
        {
            StopLocal(outputId);
        }
    }
}

/// <summary>Starts and stops app captures and hands their MP3 data to the listeners.</summary>
public sealed class StreamHub(IAudioSystem audio)
{
    private readonly ConcurrentDictionary<string, AudioStream> streams = new();

    public IReadOnlyList<AudioStream> Streams => [.. streams.Values.OrderBy(stream => stream.StartedAt)];

    /// <summary>Starts capturing an app, or returns its running stream.</summary>
    public AudioStream Start(int processId, string name)
    {
        var running = streams.Values.FirstOrDefault(stream => stream.ProcessId == processId);

        return running ?? Run(new AudioStream(NewId(), NewToken(), processId, name), token => audio.CaptureMp3(processId, token));
    }

    /// <summary>
    /// Starts a stream fed from outside: BrowseDesk sends a tab's sound as PCM to the returned encoder
    /// (via <see cref="AudioStream.IngestToken"/>). The stream ends when the encoder completes.
    /// </summary>
    public (AudioStream Stream, LiveMp3Encoder Encoder) StartIngest(string name, NAudio.Wave.WaveFormat format)
    {
        var encoder = new LiveMp3Encoder(format);
        var stream = new AudioStream(NewId(), NewToken(), 0, name) { IngestToken = NewToken(), Ingest = encoder };
        encoder.Pcm += stream.PublishPcm;
        stream.Cancellation.Token.Register(encoder.Dispose);

        return (Run(stream, token => encoder.Output.ReadAllAsync(token)), encoder);
    }

    /// <summary>Starts a direct stream (<see cref="AudioStream.ExternalUrl"/>): nothing is captured; it lasts until stopped.</summary>
    public AudioStream StartDirect(string name, string url) =>
        Run(new AudioStream(NewId(), NewToken(), 0, name) { ExternalUrl = url }, UntilStopped);

    private static async IAsyncEnumerable<byte[]> UntilStopped([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        yield break;
    }

    public AudioStream? Find(string id) => streams.GetValueOrDefault(id);

    public AudioStream? FindByToken(string token) => streams.Values.FirstOrDefault(stream => TokensMatch(stream.Token, token));

    public AudioStream? FindByIngestToken(string token) =>
        streams.Values.FirstOrDefault(stream => stream.IngestToken is not null && TokensMatch(stream.IngestToken, token));

    private AudioStream Run(AudioStream stream, Func<CancellationToken, IAsyncEnumerable<byte[]>> source)
    {
        streams[stream.Id] = stream;

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var chunk in source(stream.Cancellation.Token))
                {
                    stream.Publish(chunk);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Stream of {stream.Name} stopped: {exception.Message}");
            }
            finally
            {
                streams.TryRemove(stream.Id, out _);
                stream.Complete();
                stream.Cancellation.Cancel();
            }
        });

        return stream;
    }

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();

    private static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static bool TokensMatch(string expected, string given) =>
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(expected), System.Text.Encoding.ASCII.GetBytes(given));

    public bool Stop(string id)
    {
        if (!streams.TryRemove(id, out var stream))
        {
            return false;
        }

        stream.Cancellation.Cancel();
        stream.Complete();

        return true;
    }

    public void StopAll()
    {
        foreach (var id in streams.Keys)
        {
            Stop(id);
        }
    }
}
