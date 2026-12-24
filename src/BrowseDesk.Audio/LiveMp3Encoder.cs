using System.Diagnostics;
using System.Threading.Channels;
using NAudio.Lame;
using NAudio.Wave;

namespace BrowseDesk.Audio;

/// <summary>
/// Encodes live PCM to MP3 chunks. The sound is levelled first (<see cref="Leveler"/>: quiet material is raised, a
/// limiter keeps peaks clean), so every stream reaches the speakers at a similar loudness. Gaps (a quiet app, a
/// paused video) are filled with silence so the stream keeps its real-time pace; otherwise the speaker's player
/// runs dry and stops.
/// </summary>
public sealed class LiveMp3Encoder : IDisposable
{
    public const int Bitrate = 192;

    private readonly Channel<byte[]> chunks = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly MemoryStream mp3 = new();
    private readonly LameMP3FileWriter encoder;
    private readonly Leveler? leveler;
    private readonly Lock gate = new();
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Timer silence;
    private readonly byte[] partialFrame;
    private int partialLength;
    private long bytesWritten;
    private bool done;

    public LiveMp3Encoder(WaveFormat format, bool level = true)
    {
        Format = format;
        leveler = level && format.BitsPerSample == 16 ? new Leveler(format.SampleRate, format.Channels) : null;
        encoder = new LameMP3FileWriter(mp3, format, Bitrate);
        partialFrame = new byte[format.BlockAlign];
        silence = new Timer(_ => PadSilence(), null, 100, 50);
    }

    public WaveFormat Format { get; }

    public ChannelReader<byte[]> Output => chunks.Reader;

    /// <summary>Adds PCM in <see cref="Format"/>; pieces need not end on a sample frame.</summary>
    public void Write(ReadOnlySpan<byte> pcm)
    {
        lock (gate)
        {
            if (done)
            {
                return;
            }

            var data = new byte[partialLength + pcm.Length];
            partialFrame.AsSpan(0, partialLength).CopyTo(data);
            pcm.CopyTo(data.AsSpan(partialLength));

            var whole = data.Length - data.Length % Format.BlockAlign;
            partialLength = data.Length - whole;
            data.AsSpan(whole).CopyTo(partialFrame);

            leveler?.Process(data.AsSpan(0, whole));
            Encode(data, whole);
        }
    }

    /// <summary>Ends the stream: the output completes once the remaining chunks are read.</summary>
    public void Complete()
    {
        lock (gate)
        {
            done = true;
        }

        silence.Change(Timeout.Infinite, Timeout.Infinite);
        chunks.Writer.TryComplete();
    }

    public void Dispose()
    {
        Complete();
        silence.Dispose();
        lock (gate)
        {
            encoder.Dispose();
        }
    }

    private void PadSilence()
    {
        lock (gate)
        {
            if (done)
            {
                return;
            }

            var due = (long)(clock.Elapsed.TotalSeconds * Format.AverageBytesPerSecond) - bytesWritten;
            var gap = (int)Math.Min(due - Format.AverageBytesPerSecond / 10, Format.AverageBytesPerSecond);
            gap -= gap % Format.BlockAlign;
            if (gap > 0)
            {
                Encode(new byte[gap], gap);
            }
        }
    }

    private void Encode(byte[] pcm, int length)
    {
        if (length == 0)
        {
            return;
        }

        encoder.Write(pcm, 0, length);
        bytesWritten += length;
        if (mp3.Length > 0)
        {
            chunks.Writer.TryWrite(mp3.ToArray());
            mp3.SetLength(0);
        }
    }
}
