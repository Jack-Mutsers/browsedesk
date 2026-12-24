using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace BrowseDesk.Audio.Tests;

/// <summary>Stands in for Windows audio: fixed apps and outputs, records routing, and captures whatever a test feeds it.</summary>
public sealed class FakeAudioSystem : IAudioSystem
{
    public List<AudioApp> AppList { get; } =
    [
        new AudioApp(100, "Firefox", "Lofi - YouTube", true, null),
        new AudioApp(200, "Spotify", "Spotify Premium", false, null),
    ];

    public List<AudioOutput> OutputList { get; } =
    [
        new AudioOutput("{0.0.0.00000000}.{speakers}", "Speakers (Realtek)", false, true, true),
        new AudioOutput("{0.0.0.00000000}.{mini}", "Ontwikkelaars", true, false, false),
    ];

    public List<(int ProcessId, string? OutputId)> Routes { get; } = [];

    public List<string> Connected { get; } = [];

    /// <summary>MP3 chunks the capture of any app produces; complete it to end the capture.</summary>
    public Channel<byte[]> Capture { get; } = Channel.CreateUnbounded<byte[]>();

    public IReadOnlyList<AudioApp> Apps() => AppList;

    public IReadOnlyList<AudioOutput> Outputs() => OutputList;

    public void RouteApp(int processId, string? outputId) => Routes.Add((processId, outputId));

    public void ConnectBluetooth(string outputId)
    {
        if (!OutputList.Any(output => output.Id == outputId && output.IsBluetooth))
        {
            throw new InvalidOperationException("This output is not a Bluetooth speaker.");
        }

        Connected.Add(outputId);
    }

    /// <summary>Players opened on outputs, in order; each records the PCM it got.</summary>
    public List<FakePlayer> Players { get; } = [];

    public IAudioPlayer Play(string outputId, NAudio.Wave.WaveFormat format)
    {
        var player = new FakePlayer(outputId, format);
        Players.Add(player);
        return player;
    }

    public sealed class FakePlayer(string outputId, NAudio.Wave.WaveFormat format) : IAudioPlayer
    {
        public string OutputId { get; } = outputId;

        public NAudio.Wave.WaveFormat Format { get; } = format;

        public int BytesPlayed { get; private set; }

        public bool Disposed { get; private set; }

        public void Write(ReadOnlySpan<byte> pcm) => BytesPlayed += pcm.Length;

        public void Dispose() => Disposed = true;
    }

    public async IAsyncEnumerable<byte[]> CaptureMp3(int processId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var chunk in Capture.Reader.ReadAllAsync(cancellationToken))
        {
            yield return chunk;
        }
    }
}
