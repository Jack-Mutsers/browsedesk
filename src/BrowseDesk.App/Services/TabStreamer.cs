using System.Threading.Channels;
using BrowseDesk.Core.MiniStream;

namespace BrowseDesk.App.Services;

/// <summary>
/// Streams one tab to speakers: the tab's captured sound goes over an ingest connection to MiniDesk Audio, which
/// serves it as an MP3 stream the speakers play. With "only on the speakers" the tab is muted on this PC through
/// WebView2 (the capture is not affected, and the page cannot unmute it).
/// </summary>
public sealed class TabStreamer : IAsyncDisposable
{
    private readonly MiniDeskAudioClient client;
    private readonly TabCapture capture;
    private readonly IngestConnection ingest;
    private readonly Channel<Func<Task>> outbox = Channel.CreateBounded<Func<Task>>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task sender;
    private readonly bool wasMuted;

    private TabStreamer(BrowserTab tab, MiniDeskAudioClient client, TabCapture capture, IngestConnection ingest, HelperStream stream)
    {
        Tab = tab;
        this.client = client;
        this.capture = capture;
        this.ingest = ingest;
        Stream = stream;
        wasMuted = tab.Core.IsMuted;
        sender = Task.Run(SendAsync);

        capture.Pcm += pcm => outbox.Writer.TryWrite(() => ingest.SendPcmAsync(pcm));
        capture.NowPlaying += (title, artist) => outbox.Writer.TryWrite(() => ingest.SendNowPlayingAsync(title, artist));
    }

    public BrowserTab Tab { get; }

    public HelperStream Stream { get; }

    public static async Task<TabStreamer> StartAsync(BrowserTab tab, MiniDeskAudioClient client, bool onlyOnSpeakers)
    {
        var capture = new TabCapture(tab.Core);
        try
        {
            var info = await capture.StartAsync();
            var stream = await client.StartIngestAsync(info.Title, info.Artist, info.SampleRate, info.Channels);
            var ingest = await IngestConnection.ConnectAsync(stream.IngestUrl!);
            await ingest.SendNowPlayingAsync(info.Title, info.Artist);

            var streamer = new TabStreamer(tab, client, capture, ingest, stream);
            streamer.SetOnlyOnSpeakers(onlyOnSpeakers);
            tab.IsStreaming = true;

            return streamer;
        }
        catch
        {
            await capture.StopAsync();
            capture.Dispose();
            throw;
        }
    }

    public Task<IReadOnlyList<CastResult>> CastAsync(IEnumerable<string> speakerIds) => client.CastAsync(Stream.Id, speakerIds);

    public void SetOnlyOnSpeakers(bool onlyOnSpeakers) => Tab.Core.IsMuted = onlyOnSpeakers || wasMuted;

    public Task<bool> TogglePauseAsync() => capture.TogglePauseAsync();

    /// <summary>Stops the capture and the stream (MiniDesk Audio stops its speakers); the tab sounds here again.</summary>
    public async ValueTask DisposeAsync()
    {
        Tab.IsStreaming = false;
        Tab.Core.IsMuted = wasMuted;
        await capture.StopAsync();
        capture.Dispose();
        outbox.Writer.TryComplete();
        await sender;
        await ingest.DisposeAsync();

        try
        {
            await client.StopStreamAsync(Stream.Id);
        }
        catch (MiniDeskAudioException)
        {
        }
    }

    private async Task SendAsync()
    {
        await foreach (var send in outbox.Reader.ReadAllAsync())
        {
            try
            {
                await send();
            }
            catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException)
            {
            }
        }
    }
}
