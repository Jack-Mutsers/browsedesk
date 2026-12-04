using System.ComponentModel;
using System.Runtime.CompilerServices;
using BrowseDesk.Core.MiniStream;
using BrowseDesk.Core.Outputs;

namespace BrowseDesk.App.Services;

/// <summary>
/// One app on BrowseDesk's left side (web browser, radio, Spotify) as the Outputs panel sees it: what it plays, and
/// sending it to network speakers and to an output of this PC. Each app has its own outputs, and several can play at once.
/// </summary>
public abstract class AudioSource(MiniDeskAudioClient client) : INotifyPropertyChanged
{
    private bool isConnected;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The app's key (<see cref="AudioApps"/>).</summary>
    public abstract string App { get; }

    /// <summary>As the Outputs panel names it.</summary>
    public abstract string Name { get; }

    /// <summary>What plays now, for the Outputs panel.</summary>
    public abstract string NowPlaying { get; }

    /// <summary>There is something to send out (a tab, a station, Spotify).</summary>
    public abstract bool CanConnect { get; }

    /// <summary>The app can be silent on this PC while the speakers play it (not Spotify: Windows can't capture a muted app).</summary>
    public virtual bool CanBeSilent => true;

    /// <summary>Sent to speakers or to another output of this PC.</summary>
    public bool IsConnected { get => isConnected; protected set => Set(ref isConnected, value); }

    /// <summary>The app's stream in MiniDesk Audio, if it has one now.</summary>
    public abstract HelperStream? Stream { get; }

    /// <summary>Outputs of its own (a browser tab); null: the app's outputs in the settings.</summary>
    public virtual AppOutputs? OwnOutputs => null;

    /// <summary>A word on how it is sent, after connecting (for example that a station plays directly on the speakers).</summary>
    public virtual string? ConnectNote => null;

    /// <summary>The speakers play it on their own (a station's URL), so it is left playing when BrowseDesk closes.</summary>
    public virtual bool PlaysWithoutUs => false;

    protected MiniDeskAudioClient Client { get; } = client;

    /// <summary>Sends the app to these speakers (added to the ones it plays on already) and to <paramref name="local"/>.</summary>
    public abstract Task<IReadOnlyList<CastResult>> ConnectAsync(IReadOnlyList<string> speakers, string local);

    /// <summary>Where the app sounds on this PC (<see cref="LocalTarget"/>); applied at once when it is connected.</summary>
    public abstract Task SetLocalAsync(string local);

    /// <summary>A speaker was disconnected by hand.</summary>
    /// <summary>Unticked while it plays: the speaker plays on, and later actions no longer reach it.</summary>
    /// <summary>The speakers this source plays on and controls (unticked, released ones are not counted).</summary>
    public virtual IReadOnlyList<string> ControlledSpeakers => [];

    public virtual void Release(string speakerId) => Forget(speakerId);

    /// <summary>Ticked again while it still plays this source: later actions reach it again (it is not restarted).</summary>
    public virtual void Reclaim(string speakerId)
    {
    }

    public virtual void Forget(string speakerId)
    {
    }

    /// <summary>Stops sending: the speakers stop, and the app sounds on this PC as usual again.</summary>
    public abstract Task DisconnectAsync();

    /// <summary>MiniDesk Audio ended the stream (its last speaker was disconnected, also from elsewhere).</summary>
    public virtual Task StreamEndedAsync() => DisconnectAsync();

    /// <returns>True when it is paused now.</returns>
    public abstract Task<bool> TogglePauseAsync();

    protected void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, value))
        {
            field = value;
            Raise(name);
        }
    }

    internal void RaiseNowPlaying() => Raise(nameof(NowPlaying));
}

/// <summary>A browser tab: one tab of the web browser (with outputs of its own), or the radio's player.</summary>
public sealed class TabSource(string app, string name, Func<BrowserTab?> currentTab, Func<string> nowPlaying, MiniDeskAudioClient client, AppOutputs? outputs = null)
    : AudioSource(client)
{
    private TabStreamer? streamer;

    public override string App => app;

    public override AppOutputs? OwnOutputs => outputs;

    public override string Name => name;

    public override string NowPlaying => nowPlaying();

    public override bool CanConnect => currentTab() is not null;

    public override HelperStream? Stream => streamer?.Stream;

    /// <summary>The tab that streams, if any.</summary>
    public BrowserTab? StreamingTab => streamer?.Tab;

    public override string? ConnectNote => streamer?.IsDirect == true
        ? "This station can't be captured, so the speakers play it directly (a few seconds apart from this PC)."
        : null;

    public override async Task<IReadOnlyList<CastResult>> ConnectAsync(IReadOnlyList<string> speakers, string local)
    {
        var tab = currentTab() ?? throw new InvalidOperationException("There is nothing to play.");

        // One tab at a time: connecting another tab stops the old stream.
        if (streamer is not null && streamer.Tab != tab)
        {
            await DisconnectAsync();
        }

        if (streamer is null && outputs is not null)
        {
            // This tab's own "Silent here" mute is handed to the stream, which mutes it as chosen from now on.
            tab.Core.IsMuted = false;
        }

        streamer ??= await TabStreamer.StartAsync(tab, Client, local != LocalTarget.ThisPc, preferDirect: !LocalTarget.IsDevice(local));
        IsConnected = true;
        var results = speakers.Count > 0 ? await streamer.CastAsync(speakers) : [];
        await streamer.SetLocalAsync(local);

        return results;
    }

    public override async Task SetLocalAsync(string local)
    {
        // A station the speakers play themselves has no sound here to send to a device: capture it instead.
        if (streamer is { IsDirect: true } direct && LocalTarget.IsDevice(local))
        {
            var speakers = direct.Speakers.ToArray();
            await DisconnectAsync();
            await ConnectAsync(speakers, local);
            return;
        }

        if (streamer is not null)
        {
            await streamer.SetLocalAsync(local);
        }
        else
        {
            ApplySilence();
        }
    }

    /// <summary>
    /// A tab that is not streaming follows its own "Silent here" on this PC: muted, or sounding as usual. (While it streams,
    /// the stream mutes it as chosen.) The Radio app's player has no outputs of its own and is left alone.
    /// </summary>
    public void ApplySilence()
    {
        if (outputs is not null && streamer is null && currentTab() is { } tab)
        {
            tab.Core.IsMuted = outputs.Local == LocalTarget.Silent;
        }
    }

    /// <summary>The speakers play the station themselves: they go on without BrowseDesk.</summary>
    public override bool PlaysWithoutUs => streamer?.IsDirect == true;

    public override void Forget(string speakerId) => streamer?.Forget(speakerId);

    public override void Release(string speakerId) => streamer?.Release(speakerId);

    public override void Reclaim(string speakerId) => streamer?.Reclaim(speakerId);

    public override IReadOnlyList<string> ControlledSpeakers => streamer?.Speakers ?? [];

    public override async Task DisconnectAsync()
    {
        if (streamer is { } current)
        {
            streamer = null;
            await current.DisposeAsync();
        }

        IsConnected = false;
        ApplySilence();
    }

    public override async Task<bool> TogglePauseAsync()
    {
        if (streamer is not null && streamer.Tab == currentTab())
        {
            return await streamer.TogglePauseAsync();
        }

        if (currentTab() is not { } tab)
        {
            return false;
        }

        using var capture = new TabCapture(tab.Core);
        return await capture.TogglePauseAsync();
    }
}

/// <summary>
/// The Spotify app on this PC. To the speakers: MiniDesk Audio captures Spotify's sound (Windows process loopback). On
/// this PC: Spotify is sent to the chosen output as in the Windows volume mixer, and back to the default when it is
/// disconnected or This PC is chosen again. It can't be silent here: Windows captures nothing from a muted app.
/// </summary>
public sealed class SpotifySource(SpotifyMedia media, MiniDeskAudioClient client) : AudioSource(client)
{
    private HelperStream? stream;
    private int? routedProcess;
    private string? routedTo;

    public override string App => AudioApps.Spotify;

    public override string Name => "Spotify";

    public override string NowPlaying => media.Title is null ? (media.IsRunning ? "Spotify" : "Spotify is not open") : media.Artist is null ? media.Title : $"{media.Title} · {media.Artist}";

    public override bool CanConnect => true;

    public override bool CanBeSilent => false;

    public override HelperStream? Stream => stream;

    public SpotifyMedia Media => media;

    private SpeakerHandover handover = new();

    public override void Forget(string speakerId) => handover.Forget(speakerId);

    public override void Release(string speakerId) => handover.Release(speakerId);

    public override void Reclaim(string speakerId) => handover.Add([speakerId]);

    public override IReadOnlyList<string> ControlledSpeakers => stream is null ? [] : handover.Controlled;

    public override async Task<IReadOnlyList<CastResult>> ConnectAsync(IReadOnlyList<string> speakers, string local)
    {
        var app = await FindAsync();
        IReadOnlyList<CastResult> results = [];
        if (speakers.Count > 0)
        {
            stream ??= await Client.StartAppStreamAsync(app.ProcessId);
            IsConnected = true;
            results = await Client.CastAsync(stream.Id, speakers);
            handover.Add(speakers);
        }

        await RouteAsync(app.ProcessId, local);
        IsConnected = stream is not null || routedTo is not null;

        return results;
    }

    public override async Task SetLocalAsync(string local)
    {
        if (IsConnected)
        {
            await RouteAsync((await FindAsync()).ProcessId, local);
            IsConnected = stream is not null || routedTo is not null;
        }
    }

    public override async Task DisconnectAsync()
    {
        if (stream is { } current)
        {
            stream = null;
            try
            {
                var plan = handover.PlanStop();
                if (plan.WholeStream)
                {
                    await Client.StopStreamAsync(current.Id);
                }
                else
                {
                    // A speaker unticked while it played keeps Spotify: only the ticked ones stop.
                    foreach (var speaker in plan.Speakers)
                    {
                        await Client.StopSpeakerAsync(speaker);
                    }
                }
            }
            catch (MiniDeskAudioException)
            {
            }

            handover = new();
        }

        if (routedTo is not null && routedProcess is { } process)
        {
            routedTo = null;
            try
            {
                await Client.RouteAppAsync(process, null);
            }
            catch (MiniDeskAudioException)
            {
            }
        }

        IsConnected = false;
    }

    public override Task StreamEndedAsync()
    {
        stream = null;
        handover = new();
        IsConnected = routedTo is not null;

        return Task.CompletedTask;
    }

    public override async Task<bool> TogglePauseAsync()
    {
        await media.TogglePlayPauseAsync();

        return !media.IsPlaying;
    }

    private async Task<AudioApp> FindAsync() =>
        (await Client.AppsAsync()).FirstOrDefault(app => app.Name.Contains("Spotify", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Spotify isn't playing sound on this PC yet. Open Spotify and play something, then connect.");

    /// <summary>Sends Spotify to the chosen output; a Bluetooth speaker is connected first.</summary>
    private async Task RouteAsync(int processId, string local)
    {
        var device = LocalTarget.IsDevice(local) ? local : null;
        if (device == routedTo && processId == routedProcess)
        {
            return;
        }

        if (device is not null)
        {
            var output = (await Client.OutputsAsync()).FirstOrDefault(candidate => candidate.Id == device)
                ?? throw new InvalidOperationException("That output is not on this PC (any more).");
            if (output.IsBluetooth && !output.Connected)
            {
                await Client.ConnectOutputAsync(device);
                for (var attempt = 0; attempt < 20 && !(await Client.OutputsAsync()).Any(candidate => candidate.Id == device && candidate.Connected); attempt++)
                {
                    await Task.Delay(500);
                }
            }
        }

        // Only an app BrowseDesk sent elsewhere is sent back to the default: Spotify's own choice is left alone.
        if (device is null && routedTo is null)
        {
            return;
        }

        await Client.RouteAppAsync(processId, device);
        routedTo = device;
        routedProcess = processId;
    }
}
