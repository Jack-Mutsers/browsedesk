using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using BrowseDesk.Core.MiniStream;

namespace BrowseDesk.App.Services;

/// <summary>Stands in for the audio engine in the smoke run: two Minis with their group and a Sonos speaker, in memory. Nothing goes over the network.</summary>
internal sealed class SmokeSpeakers : HttpMessageHandler
{
    public Dictionary<string, double> Volumes { get; } = new() { ["one"] = 0.62, ["two"] = 0.4, ["group"] = 0.51, ["sonos"] = 0.2 };

    /// <summary>Speakers that don't answer: they are at another place.</summary>
    public HashSet<string> Away { get; } = [];

    /// <summary>The speakers whose volume was set, in order.</summary>
    public List<string> VolumeSetOn { get; } = [];

    public AudioEngineClient CreateClient() => new(new HttpClient(this) { BaseAddress = new Uri("http://smoke.invalid") });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath.Trim('/').Split('/');
        if (path is ["speakers", var id, "volume"])
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            if (body.TryGetProperty("level", out var level))
            {
                Volumes[id] = level.GetDouble();
                VolumeSetOn.Add(id);
            }
        }

        object? answer = path switch
        {
            ["status"] => new { streams = Array.Empty<object>() },
            ["outputs"] => Array.Empty<object>(),
            ["speakers"] => new[]
            {
                new { id = "group", name = "Smoke group", model = "Google Cast Group", host = "", port = 1, brand = "google" },
                new { id = "one", name = "Smoke Mini 1", model = "Google Nest Mini", host = "", port = 1, brand = "google" },
                new { id = "two", name = "Smoke Mini 2", model = "Google Nest Mini", host = "", port = 1, brand = "google" },
                new { id = "sonos", name = "Smoke Move", model = "Sonos Move", host = "", port = 1, brand = "sonos" },
            },
            ["speakers", var away, _] when Away.Contains(away) => null,
            ["speakers", var speaker, "status" or "volume"] => new { volume = Volumes[speaker], muted = false },
            _ => null,
        };

        return answer is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = JsonContent.Create(new { message = "Not in the smoke run" }) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer) };
    }
}
