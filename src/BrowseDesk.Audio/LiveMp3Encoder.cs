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

    /// <summary>
    /// Sound arrives in blocks (a tab's are 85 ms) that are never exactly on time. Only when it stays away this long it is a
    /// gap; filling in silence any sooner would cut slivers of it into the music.
    /// </summary>
    public static readonly TimeSpan GapAfter = TimeSpan.FromMilliseconds(300);

    /// <summary>How long after a gap sound may still turn out to be late.</summary>
    private static readonly TimeSpan CatchUpTime = TimeSpan.FromSeconds(1);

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
    private long bytesFilled;
    private long? usualLag;
    private TimeSpan catchingUpUntil;
    private bool leavingOut;
    private bool inGap;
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

    /// <summary>The same sound before it is encoded (levelled, gaps filled), in whole sample frames.</summary>
    public event Action<byte[]>? Pcm;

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
            var late = LateSound(whole);
            Encode(late > 0 ? data[late..whole] : data, whole - late);
            if (clock.Elapsed > catchingUpUntil)
            {
                usualLag = Lag();
            }
        }
    }

    /// <summary>
    /// How much of the sound that comes after a gap was only late (the page was busy): silence has taken its place already.
    /// Playing it as well would keep everything after it that much later, a little more with every gap.
    /// </summary>
    private int LateSound(int length)
    {
        if (inGap)
        {
            (inGap, leavingOut, catchingUpUntil) = (false, false, clock.Elapsed + CatchUpTime);
        }

        if (clock.Elapsed > catchingUpUntil || usualLag is not { } usual)
        {
            bytesFilled = 0;
            return 0;
        }

        // The first of it still fills the end of the gap. From where it runs ahead it is left out, until it is on time again.
        var ahead = usual - (Lag() - length);
        leavingOut = ahead > (leavingOut ? 0 : Format.AverageBytesPerSecond / 25);
        var late = leavingOut ? (int)Math.Min(length, Math.Min(ahead, bytesFilled)) : 0;
        late -= late % Format.BlockAlign;
        bytesFilled -= late;

        return late;
    }

    /// <summary>How far the stream is behind the clock, in bytes.</summary>
    private long Lag() => (long)(clock.Elapsed.TotalSeconds * Format.AverageBytesPerSecond) - bytesWritten;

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

            var due = Lag();
            inGap |= due >= GapAfter.TotalSeconds * Format.AverageBytesPerSecond;
            if (!inGap)
            {
                return;
            }

            var gap = (int)Math.Min(due - Format.AverageBytesPerSecond / 10, Format.AverageBytesPerSecond);
            gap -= gap % Format.BlockAlign;
            if (gap > 0)
            {
                Encode(new byte[gap], gap);
                bytesFilled += gap;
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
        Pcm?.Invoke(pcm.AsSpan(0, length).ToArray());
        if (mp3.Length > 0)
        {
            chunks.Writer.TryWrite(mp3.ToArray());
            mp3.SetLength(0);
        }
    }
}
