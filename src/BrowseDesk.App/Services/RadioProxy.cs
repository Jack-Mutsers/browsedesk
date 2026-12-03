using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using BrowseDesk.Core.Radio;

namespace BrowseDesk.App.Services;

/// <summary>
/// Passes radio stations through 127.0.0.1 with a CORS header. Most stations send no CORS header, which makes their
/// sound untouchable for the page (it can't be captured for the speakers or a Bluetooth device); through this proxy
/// the radio player can capture it like any tab. Only addresses BrowseDesk registered are passed on, and only on the
/// loopback address (nothing on the network can use it). The station's metadata is read on the way: the song on air.
/// </summary>
public sealed class RadioProxy : IDisposable
{
    private static readonly HttpClient Http = CreateHttp();
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<string, RadioStation> stations = new();
    private readonly CancellationTokenSource stopping = new();

    public RadioProxy()
    {
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        // On the thread pool: the audio is copied there, never through the window's thread.
        _ = Task.Run(AcceptAsync);
    }

    /// <summary>The song on air changed: the station's id (see <see cref="Register"/>) and the title.</summary>
    public event Action<string, string>? TitleChanged;

    public int Port { get; }

    /// <summary>
    /// The address of the player page for a station. The page and the station's stream come from this proxy, so the
    /// page can capture the sound. A station the proxy can't fetch plays straight from its own server instead.
    /// </summary>
    public string Register(RadioStation station, out string id)
    {
        id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(station.Url)))[..16].ToLowerInvariant();
        stations[id] = station;

        return $"http://127.0.0.1:{Port}/player/{id}";
    }

    private static string PlayerPage(string id, RadioStation station)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new { name = station.Name, stream = $"/radio/{id}", direct = station.Url });

        return $$"""
            <!doctype html>
            <html><head><meta charset="utf-8"><title>{{WebUtility.HtmlEncode(station.Name)}}</title></head>
            <body style="background:transparent">
            <audio id="radio" autoplay></audio>
            <script>
            const station = {{json}};
            const audio = document.getElementById('radio');
            window.__radioSong = song => {
                navigator.mediaSession.metadata = new MediaMetadata(song ? { title: song, artist: station.name } : { title: station.name });
            };
            window.__radioSong(null);
            // The speakers play the station itself (MiniStream), so they keep playing when BrowseDesk closes.
            audio.dataset.directUrl = station.direct;
            audio.addEventListener('error', () => {
                // The proxy could not fetch it: play it from the station itself (MiniStream then plays it on speakers directly).
                if (audio.getAttribute('src') === station.stream) {
                    audio.src = station.direct;
                    audio.play().catch(() => {});
                }
            });
            audio.src = station.stream;
            audio.play().catch(() => {});
            </script>
            </body></html>
            """;
    }

    public void Dispose()
    {
        stopping.Cancel();
        listener.Stop();
    }

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10), AutomaticDecompression = DecompressionMethods.None })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("BrowseDesk/1.0");

        return http;
    }

    private async Task AcceptAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            TcpClient connection;
            try
            {
                connection = await listener.AcceptTcpClientAsync(stopping.Token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = ServeAsync(connection);
        }
    }

    private async Task ServeAsync(TcpClient connection)
    {
        using (connection)
        {
            var network = connection.GetStream();
            try
            {
                var (method, path) = await ReadRequestAsync(network);
                if (method == "OPTIONS")
                {
                    await WriteHeadAsync(network, "204 No Content", null);
                    return;
                }

                if (method == "GET" && path.StartsWith("/player/", StringComparison.Ordinal) && stations.TryGetValue(path["/player/".Length..], out var shown))
                {
                    await WriteHeadAsync(network, "200 OK", "text/html; charset=utf-8");
                    await network.WriteAsync(Encoding.UTF8.GetBytes(PlayerPage(path["/player/".Length..], shown)));
                    return;
                }

                var id = path.StartsWith("/radio/", StringComparison.Ordinal) ? path["/radio/".Length..] : string.Empty;
                if (method is not ("GET" or "HEAD") || !stations.TryGetValue(id, out var station))
                {
                    await WriteHeadAsync(network, "404 Not Found", null);
                    return;
                }

                var stationUrl = station.Url;
                using var request = new HttpRequestMessage(HttpMethod.Get, stationUrl);
                request.Headers.Add("Icy-MetaData", "1");
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stopping.Token);
                if (!response.IsSuccessStatusCode)
                {
                    await WriteHeadAsync(network, "502 Bad Gateway", null);
                    return;
                }

                var contentType = response.Content.Headers.ContentType?.ToString() ?? DirectContentType(stationUrl);
                await WriteHeadAsync(network, "200 OK", contentType);
                if (method == "HEAD")
                {
                    return;
                }

                Stream audio = await response.Content.ReadAsStreamAsync(stopping.Token);
                if (response.Headers.TryGetValues("icy-metaint", out var values) && int.TryParse(values.FirstOrDefault(), out var interval) && interval > 0)
                {
                    var icy = new IcyStream(audio, interval);
                    icy.TitleChanged += title => TitleChanged?.Invoke(id, title);
                    audio = icy;
                }

                await using (audio)
                {
                    await audio.CopyToAsync(network, 16 * 1024, stopping.Token);
                }
            }
            catch (Exception exception) when (exception is IOException or SocketException or HttpRequestException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
                // The page stopped listening (another station, stop) or the station went away: the player sees the end.
            }
        }
    }

    private static string DirectContentType(string url) => url.Contains(".aac", StringComparison.OrdinalIgnoreCase) ? "audio/aac" : "audio/mpeg";

    private static async Task<(string Method, string Path)> ReadRequestAsync(NetworkStream network)
    {
        // Only the request line matters; the headers are read up to the blank line and ignored.
        var head = new StringBuilder();
        var buffer = new byte[1];
        while (head.Length < 16 * 1024 && !head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await network.ReadAsync(buffer) == 0)
            {
                throw new IOException("The request ended early.");
            }

            head.Append((char)buffer[0]);
        }

        var parts = head.ToString().Split("\r\n")[0].Split(' ');

        return parts.Length >= 2 ? (parts[0], parts[1]) : (string.Empty, string.Empty);
    }

    private static Task WriteHeadAsync(NetworkStream network, string status, string? contentType)
    {
        var head = $"HTTP/1.1 {status}\r\n"
            + (contentType is null ? "Content-Length: 0\r\n" : $"Content-Type: {contentType}\r\n")
            + "Access-Control-Allow-Origin: *\r\nAccess-Control-Allow-Headers: *\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";

        return network.WriteAsync(Encoding.ASCII.GetBytes(head)).AsTask();
    }
}
