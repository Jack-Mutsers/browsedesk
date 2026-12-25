using System.Threading.Channels;
using Microsoft.Net.Http.Headers;
using NAudio.Wave;

namespace BrowseDesk.Audio;

/// <summary>
/// A tab's sound as an endless WAV file, for Sonos speakers. They collect some five seconds of an MP3 stream before they
/// play it, but play a WAV file within half a second, so the sound stays with the picture. A WAV file has to say how long
/// it is: the most it can say is some six hours, and then the speaker is told to play it again.
/// </summary>
public static class WavStream
{
    public const string ContentType = "audio/wav";

    /// <summary>The most sound a WAV file can say it has, in whole sample frames.</summary>
    public const uint LongestLength = 0xFFFFFFFC;

    /// <summary>
    /// Silence a listener gets first. A speaker starts on the first bit of sound it gets, so without this reserve every block
    /// that comes a little later than the one before it is heard as a stutter. It is also how much later the sound is heard.
    /// </summary>
    public static readonly TimeSpan Reserve = TimeSpan.FromMilliseconds(100);

    private const int HeaderLength = 44;

    /// <summary>What Sonos plays without converting; a tab with another format goes out as MP3.</summary>
    public static bool Supports(WaveFormat? format) => format is { BitsPerSample: 16, Channels: 2, SampleRate: 44100 or 48000 };

    public static byte[] Header(WaveFormat format, uint length)
    {
        using var header = new MemoryStream(HeaderLength);
        using var writer = new BinaryWriter(header);
        writer.Write("RIFF"u8);
        writer.Write((uint)Math.Min((long)length + HeaderLength - 8, uint.MaxValue));
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)format.Channels);
        writer.Write(format.SampleRate);
        writer.Write(format.AverageBytesPerSecond);
        writer.Write((short)format.BlockAlign);
        writer.Write((short)format.BitsPerSample);
        writer.Write("data"u8);
        writer.Write(length);

        return header.ToArray();
    }

    /// <summary>
    /// Sends the live sound until the listener leaves, the stream stops or the length is reached (then true). A speaker also
    /// asks for a part: past the end, to see whether there is more, or from where it lost the connection; that goes on live.
    /// </summary>
    public static async Task<bool> SendAsync(HttpContext context, ChannelReader<byte[]> pcm, WaveFormat format, uint length)
    {
        var total = length + (long)HeaderLength;
        var from = RangeHeaderValue.TryParse(context.Request.Headers.Range.ToString(), out var range) && range.Ranges.Count == 1 ? range.Ranges.First().From ?? 0 : 0;
        if (from >= total)
        {
            context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            context.Response.Headers.ContentRange = $"bytes */{total}";

            return false;
        }

        var left = total - from;
        byte[] first;
        if (from < HeaderLength)
        {
            first = Header(format, length)[(int)from..];
        }
        else
        {
            // Silence up to the next whole sample frame, or the channels would be swapped.
            first = new byte[(format.BlockAlign - (from - HeaderLength) % format.BlockAlign) % format.BlockAlign];
        }

        if (from > 0)
        {
            context.Response.StatusCode = StatusCodes.Status206PartialContent;
            context.Response.Headers.ContentRange = $"bytes {from}-{total - 1}/{total}";
        }

        await context.Response.StartAsync(context.RequestAborted);
        await WriteAsync([.. first, .. new byte[(int)(Reserve.TotalSeconds * format.SampleRate) * format.BlockAlign]]);
        if (left == 0)
        {
            return true;
        }

        await foreach (var chunk in pcm.ReadAllAsync(context.RequestAborted))
        {
            await WriteAsync(chunk);
            if (left == 0)
            {
                return true;
            }
        }

        return false;

        async Task WriteAsync(byte[] data)
        {
            var count = (int)Math.Min(left, data.Length);
            await context.Response.Body.WriteAsync(data.AsMemory(0, count), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
            left -= count;
        }
    }
}
