using System.Text.RegularExpressions;

namespace BrowseDesk.Core.Radio;

/// <summary>
/// Station addresses that keep working. Radio Browser often lists a StreamTheWorld station (Veronica, Qmusic, Sky Radio…)
/// on one numbered server (https://21223.live.streamtheworld.com/VERONICAAAC.aac); such a server is taken out of service
/// now and then and answers 503. StreamTheWorld's own redirect address always sends the player to a live server.
/// </summary>
public static partial class StationUrl
{
    public static string Stable(string url)
    {
        var match = StreamTheWorldNode().Match(url);
        return match.Success
            ? "https://playerservices.streamtheworld.com/api/livestream-redirect/" + match.Groups["mount"].Value
            : url;
    }

    [GeneratedRegex(@"^https?://[a-z0-9-]+\.live\.streamtheworld\.com(:\d+)?/(?<mount>[A-Za-z0-9_]+(\.(aac|mp3))?)(\?.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex StreamTheWorldNode();
}
