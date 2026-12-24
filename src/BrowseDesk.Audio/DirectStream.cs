namespace BrowseDesk.Audio;

/// <summary>Checks and describes the URL of a direct stream (one the speakers fetch themselves).</summary>
public static class DirectStream
{
    /// <summary>Only plain web addresses: a speaker can't open anything else, and nothing local should be handed out.</summary>
    public static bool IsPlayable(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && !string.IsNullOrEmpty(uri.Host) && url!.Length <= 4000;

    /// <summary>The content type for the speaker's media player, from the file extension; most radio streams are MP3.</summary>
    public static string ContentTypeFor(string url)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".aac" or ".aacp" => "audio/aac",
            ".m4a" or ".mp4" => "audio/mp4",
            ".ogg" or ".oga" => "audio/ogg",
            ".flac" => "audio/flac",
            ".wav" => "audio/wav",
            ".m3u8" => "application/x-mpegurl",
            _ => "audio/mpeg",
        };
    }
}
