using System.IO;
using System.Reflection;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace BrowseDesk.App.Services;

public sealed record CaptureInfo(int SampleRate, int Channels, string Title, string? Artist);

/// <summary>
/// Captures the sound of a tab's main video or audio element through Assets/tab-capture.js. The script sends 16-bit
/// PCM and what plays as WebView2 web messages. A full page load in the tab ends the script, so the capture is
/// started again once the new page has loaded, and picks up the page's video when it appears. In-page changes (YouTube's
/// next video, a new player element) are followed by the script itself.
/// </summary>
public sealed class TabCapture : IDisposable
{
    private static readonly Lazy<string> Script = new(() =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("tab-capture.js")!;
        return new StreamReader(stream).ReadToEnd();
    });

    private readonly CoreWebView2 core;
    private readonly Dictionary<int, TaskCompletionSource<JsonElement>> calls = [];
    private int nextCall;
    private bool active;

    public TabCapture(CoreWebView2 core)
    {
        this.core = core;
        core.WebMessageReceived += OnMessage;
        core.NavigationCompleted += OnNavigationCompleted;
    }

    /// <summary>16-bit stereo PCM at <see cref="CaptureInfo.SampleRate"/>.</summary>
    public event Action<byte[]>? Pcm;

    public event Action<string, string?>? NowPlaying;

    /// <summary>The capture could not start again after the page changed.</summary>
    public event Action<string>? Failed;

    public async Task<CaptureInfo> StartAsync()
    {
        var info = await CallAsync("start");
        active = true;

        return new CaptureInfo(
            info.GetProperty("sampleRate").GetInt32(),
            info.GetProperty("channels").GetInt32(),
            info.GetProperty("title").GetString() ?? "Browser tab",
            info.TryGetProperty("artist", out var artist) && artist.ValueKind == JsonValueKind.String ? artist.GetString() : null);
    }

    public async Task<bool> TogglePauseAsync() => (await CallAsync("togglePause")).GetBoolean();

    public async Task StopAsync()
    {
        active = false;
        try
        {
            await CallAsync("stop");
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void Dispose()
    {
        active = false;
        core.WebMessageReceived -= OnMessage;
        core.NavigationCompleted -= OnNavigationCompleted;
    }

    /// <summary>Calls a method of the capture script (injecting it first) and waits for its result.</summary>
    private async Task<JsonElement> CallAsync(string method)
    {
        await core.ExecuteScriptAsync(Script.Value);
        var id = ++nextCall;
        var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        calls[id] = result;

        await core.ExecuteScriptAsync($$"""
            Promise.resolve().then(() => window.__browseDeskCapture.{{method}}()).then(
                (value) => window.chrome.webview.postMessage({ type: 'result', id: {{id}}, value: value ?? null }),
                (error) => window.chrome.webview.postMessage({ type: 'result', id: {{id}}, error: String(error?.message ?? error) }));
            """);

        try
        {
            return await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            throw new InvalidOperationException("The tab did not answer.");
        }
        finally
        {
            calls.Remove(id);
        }
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        JsonElement message;
        try
        {
            using var json = JsonDocument.Parse(e.WebMessageAsJson);
            message = json.RootElement.Clone();
        }
        catch (JsonException)
        {
            return;
        }

        switch (message.TryGetProperty("type", out var type) ? type.GetString() : null)
        {
            case "pcm" when active && message.TryGetProperty("data", out var data):
                Pcm?.Invoke(Convert.FromBase64String(data.GetString() ?? string.Empty));
                break;
            case "nowPlaying" when active:
                NowPlaying?.Invoke(
                    message.GetProperty("title").GetString() ?? string.Empty,
                    message.TryGetProperty("artist", out var artist) && artist.ValueKind == JsonValueKind.String ? artist.GetString() : null);
                break;
            case "result" when message.TryGetProperty("id", out var id) && calls.TryGetValue(id.GetInt32(), out var call):
                if (message.TryGetProperty("error", out var error))
                {
                    call.TrySetException(new InvalidOperationException(error.GetString()));
                }
                else
                {
                    call.TrySetResult(message.GetProperty("value"));
                }

                break;
        }
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!active || !e.IsSuccess)
        {
            return;
        }

        try
        {
            await CallAsync("restart");
        }
        catch (InvalidOperationException exception)
        {
            Failed?.Invoke(exception.Message);
        }
    }
}
