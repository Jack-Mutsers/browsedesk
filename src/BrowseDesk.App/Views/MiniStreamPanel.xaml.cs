using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using BrowseDesk.App.Services;
using BrowseDesk.Core;
using BrowseDesk.Core.MiniStream;

namespace BrowseDesk.App.Views;

/// <summary>
/// MiniStream inside BrowseDesk: scan for speakers, tick one or more, stream the current tab to them (only there, or
/// here too), control each speaker's volume, pause and disconnect. Talks to MiniDesk Audio on this PC.
/// </summary>
public partial class MiniStreamPanel : UserControl
{
    private readonly ObservableCollection<SpeakerItem> speakers = [];
    private readonly MiniDeskAudioClient client = MiniDeskAudioClient.Create();
    private readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private BrowserSettings settings = new();
    private Action save = () => { };
    private Func<BrowserTab?> activeTab = () => null;
    private TabStreamer? streamer;
    private IReadOnlyList<HelperStream> streams = [];
    private bool helperUp;

    public MiniStreamPanel()
    {
        InitializeComponent();
        Speakers.ItemsSource = speakers;
        refreshTimer.Tick += async (_, _) => await RefreshAsync();
    }

    /// <summary>The tab that streams now, if any.</summary>
    public BrowserTab? StreamingTab => streamer?.Tab;

    /// <param name="connect">False in the smoke run: it must never reach MiniDesk Audio or the speakers.</param>
    public void Initialize(BrowserSettings browserSettings, Func<BrowserTab?> currentTab, Action saveSettings, bool connect = true)
    {
        settings = browserSettings;
        activeTab = currentTab;
        save = saveSettings;
        OnlyOnSpeakers.IsChecked = settings.OnlyOnSpeakers;
        if (connect)
        {
            _ = StartAsync();
        }
        else
        {
            HelperState.Text = "Off in test runs";
            UpdateButtons();
        }
    }

    /// <summary>Call when another tab becomes the current one, or its title changes.</summary>
    public void OnActiveTabChanged()
    {
        var tab = activeTab();
        TabTitle.Text = tab is null ? "No tab" : (tab.IsStreaming ? "📡 " : string.Empty) + tab.Title;
        UpdateButtons();
    }

    /// <summary>Stops streaming (BrowseDesk closes, or the streaming tab is closed).</summary>
    public async Task StopStreamingAsync()
    {
        if (streamer is { } current)
        {
            streamer = null;
            await current.DisposeAsync();
            OnActiveTabChanged();
        }
    }

    private async Task StartAsync()
    {
        if (!await client.IsRunningAsync())
        {
            HelperState.Text = "Starting MiniDesk Audio…";
            if (MiniDeskAudioLauncher.Launch())
            {
                for (var attempt = 0; attempt < 30 && !await client.IsRunningAsync(); attempt++)
                {
                    await Task.Delay(300);
                }
            }
        }

        await RefreshAsync();
        refreshTimer.Start();

        if (helperUp && speakers.Count == 0)
        {
            OnScan(this, new RoutedEventArgs());
        }
    }

    private async Task RefreshAsync()
    {
        try
        {
            var known = await client.SpeakersAsync();
            streams = await client.StreamsAsync();
            SetHelperUp(true);

            foreach (var speaker in known)
            {
                var item = speakers.FirstOrDefault(existing => existing.Id == speaker.Id);
                if (item is null)
                {
                    item = new SpeakerItem(speaker) { IsSelected = settings.SelectedSpeakers.Contains(speaker.Id) };
                    speakers.Add(item);
                }
                else
                {
                    item.Speaker = speaker;
                }
            }

            foreach (var gone in speakers.Where(item => known.All(speaker => speaker.Id != item.Id)).ToList())
            {
                speakers.Remove(gone);
            }

            NoSpeakers.Visibility = speakers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            await Task.WhenAll(speakers.Select(RefreshSpeakerAsync));

            // MiniDesk Audio ends a tab stream when its last speaker disconnects (also from MiniDesk's page).
            // (A paused direct stream has no stream in MiniDesk Audio: it starts again when the page plays.)
            if (streamer?.Stream is { } running && streams.All(stream => stream.Id != running.Id))
            {
                await StopStreamingAsync();
                Say("The stream has ended. The tab plays on this PC again.", false);
            }
        }
        catch (MiniDeskAudioException exception)
        {
            SetHelperUp(false);
            Say(exception.Message, true);
        }

        UpdateButtons();
    }

    private async Task RefreshSpeakerAsync(SpeakerItem item)
    {
        var ours = streamer?.Stream is { } running ? streams.FirstOrDefault(stream => stream.Id == running.Id) : null;
        try
        {
            var status = await client.SpeakerStatusAsync(item.Id);
            item.IsReachable = true;
            item.Muted = status.Muted;
            if (!item.IsDraggingVolume)
            {
                item.Volume = Math.Round(status.Volume * 100);
            }

            // A speaker someone else has since cast to no longer plays this stream, even though it was sent there.
            item.PlaysOurStream = ours is not null && item.Speaker.StreamId == ours.Id && status.MediaUrl == ours.Url;
            if (item.PlaysOurStream)
            {
                item.State = "📡 " + (ours!.Title ?? ours.Name);
                item.Artist = ours.Artist;
            }
            else
            {
                item.State = status.AppName is null ? "Idle" : status.MediaTitle is null ? status.AppName : $"{status.AppName} · {status.MediaTitle}";
                item.Artist = status.MediaArtist;
            }
        }
        catch (MiniDeskAudioException)
        {
            item.IsReachable = false;
            item.PlaysOurStream = false;
            item.State = "Not reachable";
            item.Artist = null;
        }
    }

    private void SetHelperUp(bool up)
    {
        helperUp = up;
        HelperState.Text = up ? "● MiniDesk Audio" : "MiniDesk Audio not running";
        HelperState.Foreground = (System.Windows.Media.Brush)FindResource(up ? "App.Success" : "App.Danger");
        StartHelper.Visibility = up ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateButtons()
    {
        var tab = activeTab();
        Scan.IsEnabled = helperUp;
        Connect.IsEnabled = helperUp && tab is not null && speakers.Any(item => item.IsSelected);
        Connect.Content = streamer is not null && streamer.Tab == tab ? "Connect selected" : "Connect";
        Pause.IsEnabled = tab is not null;
        DisconnectAll.IsEnabled = streamer is not null;
    }

    private void Say(string text, bool error)
    {
        Message.Text = text;
        Message.Foreground = (System.Windows.Media.Brush)FindResource(error ? "App.Danger" : "App.Success");
    }

    private async void OnStartHelper(object sender, RoutedEventArgs e)
    {
        if (!MiniDeskAudioLauncher.Launch())
        {
            Say("MiniDesk Audio is not installed on this PC, or has never been started. Start it once; after that BrowseDesk starts it by itself.", true);
            return;
        }

        Say("Starting MiniDesk Audio…", false);
        for (var attempt = 0; attempt < 30 && !await client.IsRunningAsync(); attempt++)
        {
            await Task.Delay(300);
        }

        await RefreshAsync();
    }

    private async void OnScan(object sender, RoutedEventArgs e)
    {
        Scan.IsEnabled = false;
        Scan.Content = "Scanning…";
        try
        {
            var found = await client.ScanAsync();
            Say($"Found {found.Length} speaker{(found.Length == 1 ? string.Empty : "s")}.", false);
            await RefreshAsync();
        }
        catch (MiniDeskAudioException exception)
        {
            Say(exception.Message, true);
        }
        finally
        {
            Scan.Content = "Scan";
            Scan.IsEnabled = helperUp;
        }
    }

    private void OnSpeakerTicked(object sender, RoutedEventArgs e)
    {
        settings.SelectedSpeakers = [.. speakers.Where(item => item.IsSelected).Select(item => item.Id)];
        save();
        UpdateButtons();
    }

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        if (activeTab() is not { } tab)
        {
            return;
        }

        Connect.IsEnabled = false;
        Say("Connecting…", false);
        try
        {
            // One tab at a time: connecting another tab stops the old stream.
            if (streamer is not null && streamer.Tab != tab)
            {
                await StopStreamingAsync();
            }

            streamer ??= await TabStreamer.StartAsync(tab, client, settings.OnlyOnSpeakers);
            var results = await streamer.CastAsync(speakers.Where(item => item.IsSelected).Select(item => item.Id));
            var failed = results.Where(result => !result.Ok).ToList();
            string Names(IEnumerable<string> ids) => string.Join(", ", ids.Select(id => speakers.FirstOrDefault(item => item.Id == id)?.Name ?? id));

            Say(failed.Count == 0
                ? $"Streaming to {Names(results.Select(result => result.Id))}."
                    + (streamer.IsDirect ? " This station can't be captured, so the speakers play it directly (a few seconds apart from this PC)." : string.Empty)
                    + (settings.OnlyOnSpeakers ? " The tab is silent on this PC." : string.Empty)
                : $"Could not connect {Names(failed.Select(result => result.Id))}: {failed[0].Message}", failed.Count > 0);
        }
        catch (Exception exception) when (exception is MiniDeskAudioException or InvalidOperationException or System.Net.WebSockets.WebSocketException)
        {
            Say(exception.Message, true);
        }

        OnActiveTabChanged();
        await RefreshAsync();
    }

    private async void OnPause(object sender, RoutedEventArgs e)
    {
        try
        {
            bool paused;
            if (streamer is not null && streamer.Tab == activeTab())
            {
                paused = await streamer.TogglePauseAsync();
            }
            else if (activeTab() is { } tab)
            {
                using var capture = new TabCapture(tab.Core);
                paused = await capture.TogglePauseAsync();
            }
            else
            {
                return;
            }

            Pause.Content = paused ? "Play" : "Pause";
        }
        catch (InvalidOperationException exception)
        {
            Say(exception.Message, true);
        }
    }

    private async void OnDisconnectAll(object sender, RoutedEventArgs e)
    {
        await StopStreamingAsync();
        Say("Disconnected. The tab plays on this PC again.", false);
        await RefreshAsync();
    }

    private async void OnDisconnectSpeaker(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SpeakerItem item)
        {
            return;
        }

        try
        {
            streamer?.Forget(item.Id);
            await client.StopSpeakerAsync(item.Id);
            Say($"{item.Name} disconnected.", false);
        }
        catch (MiniDeskAudioException exception)
        {
            Say(exception.Message, true);
        }

        await RefreshAsync();
    }

    private void OnOnlyOnSpeakersChanged(object sender, RoutedEventArgs e)
    {
        settings.OnlyOnSpeakers = OnlyOnSpeakers.IsChecked == true;
        save();
        streamer?.SetOnlyOnSpeakers(settings.OnlyOnSpeakers);
    }

    private async void OnToggleMute(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SpeakerItem item)
        {
            await SetVolumeAsync(item, null, !item.Muted);
        }
    }

    private void OnVolumeDragStarted(object sender, DragStartedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SpeakerItem item)
        {
            item.IsDraggingVolume = true;
        }
    }

    private async void OnVolumeDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SpeakerItem item)
        {
            item.IsDraggingVolume = false;
            await SetVolumeAsync(item, item.Volume / 100, null);
        }
    }

    private async void OnVolumeClicked(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SpeakerItem { IsDraggingVolume: false } item)
        {
            await SetVolumeAsync(item, item.Volume / 100, null);
        }
    }

    private async Task SetVolumeAsync(SpeakerItem item, double? level, bool? muted)
    {
        try
        {
            var status = await client.SetVolumeAsync(item.Id, level, muted);
            item.Muted = status.Muted;
            item.Volume = Math.Round(status.Volume * 100);
        }
        catch (MiniDeskAudioException exception)
        {
            Say(exception.Message, true);
        }
    }
}
