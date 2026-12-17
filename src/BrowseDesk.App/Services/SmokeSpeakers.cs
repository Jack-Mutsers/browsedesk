using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using BrowseDesk.Core.MiniStream;

namespace BrowseDesk.App.Services;

/// <summary>Stands in for MiniDesk Audio in the smoke run: two Minis and their group, in memory. Nothing goes over the network.</summary>
internal sealed class SmokeSpeakers : HttpMessageHandler
{
    public Dictionary<string, double> Volumes { get; } = new() { ["one"] = 0.62, ["two"] = 0.4, ["group"] = 0.51 };

    /// <summary>The speakers whose volume was set, in order.</summary>
    public List<string> VolumeSetOn { get; } = [];

    public MiniDeskAudioClient CreateClient() => new(new HttpClient(this) { BaseAddress = new Uri("http://smoke.invalid") });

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
                new { id = "group", name = "Smoke group", model = "Google Cast Group", host = "", port = 1 },
                new { id = "one", name = "Smoke Mini 1", model = "Google Nest Mini", host = "", port = 1 },
                new { id = "two", name = "Smoke Mini 2", model = "Google Nest Mini", host = "", port = 1 },
            },
            ["speakers", var speaker, "status" or "volume"] => new { volume = Volumes[speaker], muted = false },
            _ => null,
        };

        return answer is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = JsonContent.Create(new { message = "Not in the smoke run" }) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(answer) };
    }
}
