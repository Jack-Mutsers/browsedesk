using BrowseDesk.Core.Radio;
using System.Threading.Channels;
using BrowseDesk.Core.MiniStream;
using BrowseDesk.Core.Outputs;

namespace BrowseDesk.App.Services;

/// <summary>
/// Streams one tab to speakers: the tab's captured sound goes over an ingest connection to MiniDesk Audio, which
/// serves it as an MP3 stream the speakers play. With "only on the speakers" the tab is muted on this PC through
/// WebView2 (the capture is not affected, and the page cannot unmute it).
///
/// A player that plays a station straight from another server (no CORS, e.g. most radio sites) can't be captured.
/// Then the stream is direct: the speakers play the station's URL themselves. Pausing the page stops the speakers,
/// playing or picking another station starts them again on the new URL.
/// </summary>
public sealed class TabStreamer : IAsyncDisposable
{
    private readonly MiniDeskAudioClient client;
    private readonly TabCapture capture;
    private readonly IngestConnection? ingest;
    private readonly Channel<Func<Task>> outbox = Channel.CreateBounded<Func<Task>>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task sender;
    private readonly bool wasMuted;
    private readonly SemaphoreSlim directGate = new(1, 1);
    private readonly SpeakerHandover handover = new();
    private string? directUrl;
    private bool disposed;

    private TabStreamer(BrowserTab tab, MiniDeskAudioClient client, TabCapture capture, IngestConnection? ingest, HelperStream stream, string? directUrl)
    {
        Tab = tab;
        this.client = client;
        this.capture = capture;
        this.ingest = ingest;
        this.directUrl = directUrl;
        Stream = stream;
        wasMuted = tab.Core.IsMuted;
        sender = Task.Run(SendAsync);

        if (ingest is not null)
        {
            capture.Pcm += pcm => outbox.Writer.TryWrite(() => ingest.SendPcmAsync(pcm));
            capture.NowPlaying += (title, artist) => outbox.Writer.TryWrite(() => ingest.SendNowPlayingAsync(title, artist));
        }
        else
        {
            capture.Direct += (url, paused, title, artist) => _ = FollowDirectAsync(url, paused, title, artist);
        }
    }

    public BrowserTab Tab { get; }

    /// <summary>The stream in MiniDesk Audio; null while a direct stream is paused (the speakers are stopped then).</summary>
    public HelperStream? Stream { get; private set; }

    /// <summary>The speakers play the page's station themselves (it can't be captured).</summary>
    public bool IsDirect => ingest is null;

    /// <param name="silentHere">Mute the tab on this PC (the capture still gets its sound).</param>
    /// <param name="preferDirect">A live station goes to the speakers as its own URL, so they keep playing it without BrowseDesk.</param>
    public static async Task<TabStreamer> StartAsync(BrowserTab tab, MiniDeskAudioClient client, bool silentHere, bool preferDirect = false)
    {
        var capture = new TabCapture(tab.Core);
        try
        {
            var info = await capture.StartAsync(preferDirect);
            TabStreamer streamer;
            if (info.DirectUrl is { } url)
            {
                var direct = await client.StartDirectAsync(StationUrl.Stable(url), info.Title, info.Artist);
                streamer = new TabStreamer(tab, client, capture, null, direct, url);
            }
            else
            {
                var stream = await client.StartIngestAsync(info.Title, info.Artist, info.SampleRate, info.Channels);
                var ingest = await IngestConnection.ConnectAsync(stream.IngestUrl!);
                await ingest.SendNowPlayingAsync(info.Title, info.Artist);
                streamer = new TabStreamer(tab, client, capture, ingest, stream, null);
            }

            streamer.SetSilentHere(silentHere);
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

    public async Task<IReadOnlyList<CastResult>> CastAsync(IEnumerable<string> speakerIds)
    {
        handover.Add(speakerIds);

        // A paused direct stream starts on the speakers when the page plays again.
        return Stream is { } stream ? await client.CastAsync(stream.Id, speakerIds) : [];
    }

    /// <summary>A speaker was disconnected by hand: a direct stream doesn't start it again on the next station.</summary>
    public void Forget(string speakerId) => handover.Forget(speakerId);

    /// <summary>The speaker was unticked while it plays: it plays on, and what this tab does next no longer reaches it.</summary>
    public void Release(string speakerId) => handover.Release(speakerId);

    /// <summary>Ticked again while it still plays this tab: it is controlled again, without starting it over.</summary>
    public void Reclaim(string speakerId) => handover.Add([speakerId]);

    /// <summary>The speakers this tab was sent to.</summary>
    public IReadOnlyList<string> Speakers => handover.Controlled;

    public void SetSilentHere(bool silentHere) => Tab.Core.IsMuted = silentHere || wasMuted;

    /// <summary>The output of this PC that MiniDesk Audio plays the stream on (a Bluetooth speaker), if any.</summary>
    public string? LocalOutput { get; private set; }

    /// <summary>
    /// Where the tab sounds on this PC (<see cref="LocalTarget"/>): silent, here as usual, or on another output such as a
    /// Bluetooth speaker. Then the tab is muted and MiniDesk Audio plays the stream on that output (it connects a
    /// Bluetooth speaker first).
    /// </summary>
    public async Task SetLocalAsync(string local)
    {
        var device = LocalTarget.IsDevice(local) ? local : null;
        if (device is not null && IsDirect)
        {
            SetSilentHere(false);
            throw new InvalidOperationException("This station plays straight from its own server, so it can't be sent to another device of this PC; it plays here instead.");
        }

        SetSilentHere(local != LocalTarget.ThisPc);
        if (device == LocalOutput || Stream is not { } stream)
        {
            return;
        }

        if (LocalOutput is { } previous)
        {
            LocalOutput = null;
            try
            {
                await client.StopLocalAsync(stream.Id, previous);
            }
            catch (MiniDeskAudioException)
            {
            }
        }

        if (device is not null)
        {
            await client.PlayLocalAsync(stream.Id, device);
            LocalOutput = device;
        }
    }

    public Task<bool> TogglePauseAsync() => capture.TogglePauseAsync();

    /// <summary>Stops the capture and the stream (MiniDesk Audio stops its speakers); the tab sounds here again.</summary>
    public async ValueTask DisposeAsync()
    {
        disposed = true;
        Tab.IsStreaming = false;
        Tab.Core.IsMuted = wasMuted;
        await capture.StopAsync();
        capture.Dispose();
        outbox.Writer.TryComplete();
        await sender;
        if (ingest is not null)
        {
            await ingest.DisposeAsync();
        }

        await directGate.WaitAsync();
        try
        {
            await StopCurrentStreamAsync();
        }
        finally
        {
            directGate.Release();
        }
    }

    /// <summary>The page paused, played or switched station: stop the speakers, or start them on the (new) URL.</summary>
    private async Task FollowDirectAsync(string url, bool paused, string title, string? artist)
    {
        await directGate.WaitAsync();
        try
        {
            if (disposed)
            {
                return;
            }

            if (paused || url != directUrl)
            {
                await StopCurrentStreamAsync();
            }

            directUrl = url;
            if (!paused && Stream is null)
            {
                Stream = await client.StartDirectAsync(StationUrl.Stable(url), title, artist);
                if (handover.Controlled.Count > 0)
                {
                    await client.CastAsync(Stream.Id, handover.Controlled);
                }
            }
        }
        catch (MiniDeskAudioException)
        {
        }
        finally
        {
            directGate.Release();
        }
    }

    private async Task StopCurrentStreamAsync()
    {
        if (Stream is not { } stream)
        {
            return;
        }

        Stream = null;
        var plan = handover.PlanStop();
        try
        {
            if (plan.WholeStream)
            {
                await client.StopStreamAsync(stream.Id);
                return;
            }

            // A speaker that was unticked while it played keeps the stream: only the ticked ones (and this PC's output) stop.
            foreach (var speaker in plan.Speakers)
            {
                await client.StopSpeakerAsync(speaker);
            }

            if (LocalOutput is { } local)
            {
                LocalOutput = null;
                await client.StopLocalAsync(stream.Id, local);
            }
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
