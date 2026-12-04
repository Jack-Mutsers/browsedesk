using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BrowseDesk.Core.Radio;

/// <summary>An internet radio station: its stream URL and what the station list shows about it.</summary>
public sealed record RadioStation(string Name, string Url, string Country = "", string Tags = "", string Codec = "", int Bitrate = 0);

public class RadioBrowserException(string message) : Exception(message);

/// <summary>
/// Searches Radio Browser (radio-browser.info), a free and open directory of internet radio stations, like the MiniDesk
/// web app does. Only working stations in formats a browser and a Nest speaker can play are returned, most voted first;
/// HLS stations are left out (a speaker can't follow them through BrowseDesk).
/// </summary>
public sealed class RadioBrowserClient(HttpClient http)
{
    public const string DefaultAddress = "https://de1.api.radio-browser.info";

    private static readonly string[] PlayableCodecs = ["MP3", "AAC", "AAC+", "OGG"];

    public static RadioBrowserClient Create()
    {
        var http = new HttpClient { BaseAddress = new Uri(DefaultAddress), Timeout = TimeSpan.FromSeconds(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("BrowseDesk/1.0");
        return new RadioBrowserClient(http);
    }

    /// <summary>Stations whose name matches, or with that tag (genre) when <paramref name="byTag"/>; empty: the most popular.</summary>
    public async Task<IReadOnlyList<RadioStation>> SearchAsync(string text, bool byTag = false, CancellationToken cancellationToken = default)
    {
        var query = new List<string> { "hidebroken=true", "order=votes", "reverse=true", "limit=100" };
        if (!string.IsNullOrWhiteSpace(text))
        {
            query.Add($"{(byTag ? "tag" : "name")}={Uri.EscapeDataString(byTag ? text.Trim().ToLowerInvariant() : text.Trim())}");
        }

        List<Entry>? entries;
        try
        {
            entries = await http.GetFromJsonAsync<List<Entry>>("/json/stations/search?" + string.Join('&', query), cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            throw new RadioBrowserException(exception.StatusCode is { } status
                ? $"The station directory answered with an error ({(int)status})."
                : "The station directory cannot be reached.");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RadioBrowserException("The station directory did not answer in time.");
        }
        catch (JsonException)
        {
            throw new RadioBrowserException("The station directory sent something unexpected.");
        }

        var stations = new List<RadioStation>();
        foreach (var entry in entries ?? [])
        {
            var url = string.IsNullOrWhiteSpace(entry.UrlResolved) ? entry.Url : entry.UrlResolved;
            var codec = (entry.Codec ?? string.Empty).ToUpperInvariant();
            if (url is null || !PlayableCodecs.Contains(codec) || entry.Hls == 1
                || !(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                || stations.Any(station => station.Url == url))
            {
                continue;
            }

            var tags = string.Join(", ", (entry.Tags ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(4));
            stations.Add(new RadioStation((entry.Name ?? url).Trim(), url, entry.CountryCode ?? string.Empty, tags, codec, entry.Bitrate));
            if (stations.Count == 40)
            {
                break;
            }
        }

        return stations;
    }

    private sealed record Entry(
        string? Name,
        string? Url,
        [property: JsonPropertyName("url_resolved")] string? UrlResolved,
        string? Tags,
        [property: JsonPropertyName("countrycode")] string? CountryCode,
        string? Codec,
        int Bitrate,
        int Hls);
}
