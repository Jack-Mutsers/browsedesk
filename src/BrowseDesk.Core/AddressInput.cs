using System.Net;
using System.Text.RegularExpressions;

namespace BrowseDesk.Core;

/// <summary>Turns what is typed in the address bar into a URL: a web address as is, anything else a search.</summary>
public static partial class AddressInput
{
    public const string DefaultSearch = "https://duckduckgo.com/?q={0}";

    private static readonly string[] Schemes = ["http://", "https://", "file://", "about:", "edge://", "chrome-extension://", "extension://", "view-source:", "data:"];

    public static string ToUrl(string input, string searchTemplate = DefaultSearch)
    {
        var text = input.Trim();
        if (text.Length == 0)
        {
            return "about:blank";
        }

        if (Schemes.Any(scheme => text.StartsWith(scheme, StringComparison.OrdinalIgnoreCase)))
        {
            return text;
        }

        if (!text.Contains(' ') && LooksLikeHost(text))
        {
            // Local development sites (ServerDesk's *.test, localhost, IP addresses) usually have no HTTPS.
            var host = HostPart().Match(text).Groups["host"].Value;
            return (IsLocal(host) ? "http://" : "https://") + text;
        }

        return string.Format(searchTemplate, Uri.EscapeDataString(text));
    }

    /// <summary>What to show in the address bar for a URL: the URL itself, nothing for a new empty tab.</summary>
    public static string Display(string? url) => url is null or "about:blank" ? string.Empty : url;

    private static bool LooksLikeHost(string text)
    {
        var host = HostPart().Match(text).Groups["host"].Value;
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(host, out _)
            || DomainName().IsMatch(host);
    }

    private static bool IsLocal(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".test", StringComparison.OrdinalIgnoreCase)
        || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || IPAddress.TryParse(host, out _);

    [GeneratedRegex(@"^(?<host>[^/:?#]+)(:\d+)?([/?#].*)?$")]
    private static partial Regex HostPart();

    [GeneratedRegex(@"^([a-z0-9-]+\.)+[a-z][a-z0-9-]*$", RegexOptions.IgnoreCase)]
    private static partial Regex DomainName();
}
