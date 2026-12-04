using System.Text;
using System.Text.RegularExpressions;

namespace BrowseDesk.Core.Radio;

/// <summary>
/// Reads an internet radio stream that was asked for its metadata (<c>Icy-MetaData: 1</c>): the server puts a metadata
/// block after every <c>icy-metaint</c> bytes of audio. This stream returns only the audio and reports the title of
/// the song now on air (<c>StreamTitle='Artist - Song';</c>) when it changes.
/// </summary>
public sealed partial class IcyStream(Stream inner, int metaInterval) : Stream
{
    private readonly int interval = metaInterval;
    private int audioLeft = metaInterval;
    private string? title;

    /// <summary>The song now on air changed (raised on the reading thread).</summary>
    public event Action<string>? TitleChanged;

    public string? Title => title;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.Length == 0)
        {
            return 0;
        }

        if (audioLeft == 0)
        {
            if (!await ReadMetadataAsync(cancellationToken))
            {
                return 0;
            }

            audioLeft = interval;
        }

        var read = await inner.ReadAsync(buffer[..Math.Min(buffer.Length, audioLeft)], cancellationToken);
        audioLeft -= read;

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>The title in a metadata block, or null when it has none. Stations use Latin-1 as often as UTF-8.</summary>
    public static string? ParseTitle(ReadOnlySpan<byte> metadata)
    {
        var text = DecodeText(metadata.TrimEnd((byte)0));
        var match = StreamTitle().Match(text);

        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    /// <returns>False at the end of the stream.</returns>
    private async Task<bool> ReadMetadataAsync(CancellationToken cancellationToken)
    {
        var lengthByte = new byte[1];
        if (await inner.ReadAsync(lengthByte, cancellationToken) == 0)
        {
            return false;
        }

        if (lengthByte[0] == 0)
        {
            return true;
        }

        var metadata = new byte[lengthByte[0] * 16];
        try
        {
            await inner.ReadExactlyAsync(metadata, cancellationToken);
        }
        catch (EndOfStreamException)
        {
            return false;
        }

        if (ParseTitle(metadata) is { Length: > 0 } now && now != title)
        {
            title = now;
            TitleChanged?.Invoke(now);
        }

        return true;
    }

    [GeneratedRegex("StreamTitle='(.*?)';", RegexOptions.Singleline)]
    private static partial Regex StreamTitle();
}
