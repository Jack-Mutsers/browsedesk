namespace BrowseDesk.Core;

/// <summary>
/// Strips YouTube's automatic Mix from a link. A video opened from the home page or the sidebar often carries
/// <c>start_radio=1</c> and a Mix playlist (<c>list=RD…</c>); YouTube then fills the queue with 25 videos of its own
/// and keeps topping it up. Without those parameters the video plays on its own and the queue holds only what you add.
/// Real playlists (<c>list=PL…</c>, your own or a channel's) are kept. YouTube Music is left alone: its radio is what
/// people go there for.
/// </summary>
public static class YouTubeMix
{
    private static readonly string[] Hosts = ["youtube.com", "www.youtube.com", "m.youtube.com", "youtu.be"];

    /// <summary>The link without the Mix, or null when there is nothing to strip (or it is not a YouTube link).</summary>
    public static string? Strip(string? url)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || !Hosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase)
            || uri.Query.Length <= 1)
        {
            return null;
        }

        var parameters = uri.Query[1..].Split('&');
        var mix = parameters.Any(parameter => Name(parameter) == "list" && Value(parameter).StartsWith("RD", StringComparison.Ordinal));
        var kept = parameters.Where(parameter => Name(parameter) switch
        {
            "start_radio" => false,
            "list" => !mix,
            // The position in the Mix and its tracking value mean nothing without it.
            "index" or "pp" => !mix,
            _ => true,
        }).ToArray();

        if (kept.Length == parameters.Length)
        {
            return null;
        }

        var query = kept.Length == 0 ? string.Empty : "?" + string.Join('&', kept);
        return uri.GetLeftPart(UriPartial.Path) + query + uri.Fragment;
    }

    private static string Name(string parameter) => parameter.Split('=', 2)[0];

    private static string Value(string parameter) => parameter.Split('=', 2) is [_, var value] ? value : string.Empty;
}
