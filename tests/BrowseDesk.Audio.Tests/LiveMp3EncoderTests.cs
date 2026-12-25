using NAudio.Wave;

namespace BrowseDesk.Audio.Tests;

public class LiveMp3EncoderTests
{
    private const int BytesPerSecond = 48000 * 4;

    /// <summary>A tab's blocks come 85 ms apart, give or take: slivers of silence between them would be heard as stutter.</summary>
    [Fact]
    public async Task FillsAGapButNotTheTimeBetweenBlocks()
    {
        using var encoder = new LiveMp3Encoder(new WaveFormat(48000, 16, 2), level: false);
        var received = new List<byte>();
        encoder.Pcm += received.AddRange;
        var block = Enumerable.Repeat((byte)7, 4096 * 4).ToArray();

        foreach (var wait in new[] { 140, 60, 110, 80, 90, 75 })
        {
            await Task.Delay(wait);
            encoder.Write(block);
        }

        Assert.Equal(6 * block.Length, received.Count);
        Assert.DoesNotContain((byte)0, received);

        await Task.Delay(1000);
        encoder.Complete();
        var silence = received.Skip(6 * block.Length).ToList();
        Assert.All(silence, value => Assert.Equal(0, value));
        Assert.InRange(silence.Count, BytesPerSecond / 2, BytesPerSecond * 2);
    }

    /// <summary>A page that hangs sends its sound afterwards, all at once: that must not make the stream later for good.</summary>
    [Fact]
    public async Task SoundThatWasOnlyLateDoesNotAddDelay()
    {
        using var encoder = new LiveMp3Encoder(new WaveFormat(48000, 16, 2), level: false);
        long received = 0;
        encoder.Pcm += pcm => received += pcm.Length;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var sent = 0;

        // 20 ms blocks; the page hangs twice for 600 ms.
        for (var step = 0; step < 100; step++)
        {
            var until = TimeSpan.FromMilliseconds(20 * (step + 1));
            if (step is >= 20 and < 50 or >= 60 and < 90)
            {
                until = TimeSpan.FromMilliseconds(step < 50 ? 1000 : 1800);
            }

            if (until > clock.Elapsed)
            {
                await Task.Delay(until - clock.Elapsed);
            }

            encoder.Write(new byte[BytesPerSecond / 50]);
            sent++;
        }

        // In step with the clock, not a second ahead of it.
        var ahead = received / (double)BytesPerSecond - clock.Elapsed.TotalSeconds;
        Assert.Equal(100, sent);
        Assert.InRange(ahead, -0.3, 0.1);
    }
}
