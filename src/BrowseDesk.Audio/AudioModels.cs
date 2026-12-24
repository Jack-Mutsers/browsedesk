namespace BrowseDesk.Audio;

/// <summary>An app that has an audio session on this PC, identified by its root process (the whole tree is captured).</summary>
public sealed record AudioApp(int ProcessId, string Name, string Title, bool Playing, string? OutputId);

/// <summary>A playback device (speakers, headset, Bluetooth speaker).</summary>
public sealed record AudioOutput(string Id, string Name, bool IsBluetooth, bool Connected, bool IsDefault);

/// <summary>Everything the engine needs from Windows audio, so the HTTP API can be tested with a fake.</summary>
public interface IAudioSystem
{
    IReadOnlyList<AudioApp> Apps();

    IReadOnlyList<AudioOutput> Outputs();

    /// <summary>Sends an app's sound to an output, or back to the Windows default when <paramref name="outputId"/> is null.</summary>
    void RouteApp(int processId, string? outputId);

    /// <summary>Asks Windows to reconnect a paired Bluetooth speaker.</summary>
    void ConnectBluetooth(string outputId);

    /// <summary>Captures the sound of a process tree as MP3 until cancelled.</summary>
    IAsyncEnumerable<byte[]> CaptureMp3(int processId, CancellationToken cancellationToken);

    /// <summary>Plays PCM in <paramref name="format"/> on an output (a Bluetooth speaker, headphones) until disposed.</summary>
    IAudioPlayer Play(string outputId, NAudio.Wave.WaveFormat format);
}

/// <summary>Live playback on one output: written PCM plays as it comes; gaps play as silence.</summary>
public interface IAudioPlayer : IDisposable
{
    void Write(ReadOnlySpan<byte> pcm);
}
