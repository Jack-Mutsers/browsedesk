using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using BrowseDesk.App.Services;
using BrowseDesk.Core;
using BrowseDesk.Core.MiniStream;
using BrowseDesk.Core.Outputs;

namespace BrowseDesk.App.Views;

/// <summary>
/// The outputs of the app chosen on the left (web browser, radio, Spotify): the Google and Sonos speakers it streams to, and
/// where it sounds on this PC (silent, here as usual, or another output such as a Bluetooth speaker). Each app has its
/// own outputs and they can play at the same time. Talks to the audio engine on this PC.
/// </summary>
public partial class OutputsPanel : UserControl
{
    private readonly ObservableCollection<SpeakerItem> speakers = [];
    private readonly ObservableCollection<LocalChoice> localChoices = [];
    private readonly ListCollectionView shownSpeakers;
    private readonly OutputTypeItem[] outputTypes =
    [
        new(OutputTypes.Google, "Google speakers"),
        new(OutputTypes.Sonos, "Sonos speakers"),
        new(OutputTypes.ThisPc, "On this PC"),
    ];
    private readonly ObservableCollection<OutputTypeItem> shownTypes = [];
    private readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromSeconds(4) };
    private AudioEngineClient client = null!;
    private Func<Task> startEngine = () => Task.CompletedTask;
    private BrowserSettings settings = new();
    private Action save = () => { };
    private Func<string, AudioSource?> sourceFor = _ => null;
    private Func<IReadOnlyList<AudioSource>> allSources = () => [];
    private AudioSource? source;
    private IReadOnlyList<EngineStream> streams = [];
    private IReadOnlyList<AudioOutput> outputs = [];
    private string outputsKey = string.Empty;
    private bool engineUp;
    private bool buildingChoices;
    private bool updatingTypes;
    private string filteredType = string.Empty;
    private VolumeDampener? dampener;

    public OutputsPanel()
    {
        InitializeComponent();
        shownSpeakers = new ListCollectionView(speakers) { Filter = item => ((SpeakerItem)item).Speaker.Brand == ShownType };
        Speakers.ItemsSource = shownSpeakers;
        LocalChoices.ItemsSource = localChoices;
        OutputType.ItemsSource = shownTypes;
        UpdateOutputTypes();
        refreshTimer.Tick += async (_, _) => await RefreshAsync();
    }

    /// <summary>The type of output shown now (<see cref="OutputTypes"/>).</summary>
    internal string ShownType => (OutputType.SelectedItem as OutputTypeItem)?.Key ?? OutputTypes.Google;

    /// <summary>Shows one type of output (also from the smoke run); the choice is kept for the next start.</summary>
    internal void ShowOutputType(string key)
    {
        settings.OutputsView = key;
        UpdateOutputTypes();
    }

    private void OnOutputTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingTypes && OutputType.SelectedItem is OutputTypeItem type && settings.OutputsView != type.Key)
        {
            ShowOutputType(type.Key);
            save();
        }
    }

    /// <summary>
    /// Lists the speaker systems that are here, and shows the chosen one. Where only the other system is (Minis at work,
    /// Sonos at home) that one shows, without changing the choice.
    /// </summary>
    private void UpdateOutputTypes()
    {
        var keys = OutputTypes.Shown(speakers.Select(item => (item.Speaker.Brand, item.IsReachable)));
        var wanted = outputTypes.Where(type => keys.Contains(type.Key)).ToList();
        var selected = wanted.First(type => type.Key == OutputTypes.Choose(settings.OutputsView, keys));
        updatingTypes = true;
        try
        {
            if (!shownTypes.SequenceEqual(wanted))
            {
                shownTypes.Clear();
                wanted.ForEach(shownTypes.Add);
            }

            OutputType.SelectedItem = selected;
        }
        finally
        {
            updatingTypes = false;
        }

        var onThisPc = selected.Key == OutputTypes.ThisPc;
        SpeakerSection.Visibility = onThisPc ? Visibility.Collapsed : Visibility.Visible;
        LocalSection.Visibility = onThisPc ? Visibility.Visible : Visibility.Collapsed;
        Scan.Visibility = SpeakerSection.Visibility;
        NetworkButtons.Visibility = SpeakerSection.Visibility;
        if (filteredType != selected.Key)
        {
            // Only on a switch: it makes the rows anew, which would break off dragging a volume.
            filteredType = selected.Key;
            shownSpeakers.Refresh();
        }

        NoSpeakers.Visibility = shownSpeakers.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
        ShowSummaries();
    }

    /// <summary>The ticked speakers of the systems that are here. The ticks of the other place are kept, but not used here.</summary>
    private IEnumerable<SpeakerItem> TickedHere() => speakers.Where(item => item.IsSelected && shownTypes.Any(type => type.Key == item.Speaker.Brand));

    /// <summary>What each type has chosen, shown in the dropdown: "2 ticked", "Silent here".</summary>
    private void ShowSummaries()
    {
        foreach (var type in outputTypes)
        {
            var known = speakers.Where(item => item.Speaker.Brand == type.Key).ToList();
            var ticked = known.Where(item => item.IsSelected).Select(item => item.Name).ToList();
            type.Summary = type.Key == OutputTypes.ThisPc
                ? localChoices.FirstOrDefault(choice => choice.IsChecked)?.Label ?? string.Empty
                : ticked.Count switch
                {
                    0 => known.Count == 0 ? "No speakers found yet" : "None ticked",
                    1 or 2 => string.Join(", ", ticked),
                    _ => $"{ticked.Count} speakers ticked",
                };
        }
    }

    /// <summary>The app whose outputs are shown.</summary>
    public AudioSource? Source => source;

    /// <param name="sourceOf">The source an app shows: for the web browser, the selected tab's.</param>
    /// <param name="everySource">Every source (each tab, the radio, Spotify): for the speakers' state and closing.</param>
    /// <param name="connect">False in the smoke run: it must never reach the speakers.</param>
    /// <param name="start">Starts the audio engine (does nothing when it runs).</param>
    public void Initialize(BrowserSettings browserSettings, AudioEngineClient audioClient, Func<string, AudioSource?> sourceOf,
        Func<IEnumerable<AudioSource>> everySource, Action saveSettings, bool connect = true, Func<Task>? start = null)
    {
        settings = browserSettings;
        client = audioClient;
        startEngine = start ?? startEngine;
        sourceFor = sourceOf;
        allSources = () => [.. everySource()];
        save = saveSettings;
        dampener = new VolumeDampener(settings.VolumesBeforeDampening,
            async speaker => (await client.SpeakerStatusAsync(speaker)).Volume,
            (speaker, volume) => client.SetVolumeAsync(speaker, volume, null), save);

        ShowApp(settings.SelectedApp);
        ShowOutputType(settings.OutputsView);
        if (connect)
        {
            _ = StartAsync();
        }
        else
        {
            EngineState.Text = "Off in test runs";
            UpdateButtons();
        }
    }

    /// <summary>Shows the outputs of another app, or of the tab now selected in the web browser.</summary>
    public void ShowApp(string app)
    {
        var shown = sourceFor(app);
        if (shown != source)
        {
            if (source is not null)
            {
                source.PropertyChanged -= OnSourceChanged;
            }

            source = shown;
            if (source is not null)
            {
                source.PropertyChanged += OnSourceChanged;
            }
        }

        if (source is null)
        {
            Heading.Text = "Outputs";
            UpdateButtons();
            return;
        }

        Heading.Text = $"Outputs · {source.Name}";
        var chosen = Chosen(source);
        foreach (var item in speakers)
        {
            item.IsSelected = chosen.Speakers.Contains(item.Id);
        }

        BuildLocalChoices();
        ShowSpeakerStates();
        Say(string.Empty, false);
        OnSourceUpdated();
    }

    /// <summary>Call when what the shown app plays changes (another tab, a new title).</summary>
    public void OnSourceUpdated()
    {
        SourceTitle.Text = source is null ? string.Empty : (source.IsConnected ? "📡 " : string.Empty) + source.NowPlaying;
        UpdateButtons();
    }

    /// <summary>Stops every app's streams and outputs (BrowseDesk closes).</summary>
    public async Task DisconnectEverythingAsync()
    {
        // A station the speakers play themselves goes on: closing BrowseDesk doesn't silence them.
        foreach (var each in allSources().Where(each => each.IsConnected && !each.PlaysWithoutUs))
        {
            await each.DisconnectAsync();
        }
    }

    private void OnSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender == source)
        {
            Dispatcher.BeginInvoke(OnSourceUpdated);
        }
    }

    private async Task StartAsync()
    {
        await StartEngineAsync();
        refreshTimer.Start();

        // Nothing known answers: a first start, or another place with other speakers.
        if (engineUp && !speakers.Any(item => item.IsReachable))
        {
            OnScan(this, new RoutedEventArgs());
        }
    }

    private async Task StartEngineAsync()
    {
        EngineState.Text = "Starting…";
        string? problem = null;
        try
        {
            await startEngine();
        }
        catch (Exception exception) when (exception is System.IO.IOException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            problem = "The audio engine could not start: " + exception.Message;
        }

        await RefreshAsync();
        if (problem is not null)
        {
            Say(problem, true);
        }
    }

    private async Task RefreshAsync()
    {
        try
        {
            var known = await client.SpeakersAsync();
            streams = await client.StreamsAsync();
            outputs = await client.OutputsAsync();
            SetEngineUp(true);

            var chosen = source is null ? [] : Chosen(source).Speakers;
            foreach (var speaker in known)
            {
                var item = speakers.FirstOrDefault(existing => existing.Id == speaker.Id);
                if (item is null)
                {
                    speakers.Add(new SpeakerItem(speaker) { IsSelected = chosen.Contains(speaker.Id) });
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

            await Task.WhenAll(speakers.ToList().Select(RefreshSpeakerAsync));
            UpdateOutputTypes();
            ShowSpeakerStates();

            var key = string.Join('|', outputs.Select(output => $"{output.Id}:{output.Name}:{output.Connected}:{output.IsDefault}"));
            if (key != outputsKey)
            {
                outputsKey = key;
                BuildLocalChoices();
            }

            // The audio engine ends a stream when its last speaker and output stop .
            // (A paused direct stream has no stream in the audio engine: it starts again when the page plays.)
            foreach (var each in allSources())
            {
                if (each.Stream is { } running && streams.All(stream => stream.Id != running.Id))
                {
                    await each.StreamEndedAsync();
                    if (each == source && !each.IsConnected)
                    {
                        Say($"The stream has ended. {each.Name} plays on this PC again.", false);
                    }
                }
            }
        }
        catch (AudioEngineException exception)
        {
            SetEngineUp(false);
            Say(exception.Message, true);
        }

        OnSourceUpdated();
    }

    private async Task RefreshSpeakerAsync(SpeakerItem item)
    {
        try
        {
            var status = await client.SpeakerStatusAsync(item.Id);
            item.IsReachable = true;
            item.Muted = status.Muted;
            if (!item.IsDraggingVolume)
            {
                item.Volume = Math.Round(status.Volume * 100);
            }

            // A speaker someone else has since cast to no longer plays the stream, even though it was sent there.
            item.PlayingSource = allSources().FirstOrDefault(each => each.Stream is { } running
                && item.Speaker.StreamId == running.Id
                && streams.FirstOrDefault(stream => stream.Id == running.Id) is { } known
                && status.MediaUrl == known.Url);
            item.PlaysReleasedStream = item.PlayingSource is null && status.AppName is not null
                && item.Speaker.StreamId is { } streamId && streams.Any(stream => stream.Id == streamId);
            item.State = status.AppName is null ? "Idle" : status.MediaTitle is null ? status.AppName : $"{status.AppName} · {status.MediaTitle}";
            item.Artist = status.MediaArtist;
        }
        catch (AudioEngineException)
        {
            item.IsReachable = false;
            item.PlayingSource = null;
            item.PlaysReleasedStream = false;
            item.State = "Not reachable";
            item.Artist = null;
        }
    }

    /// <summary>Which speakers play the shown app, and which play another of BrowseDesk's apps.</summary>
    private void ShowSpeakerStates()
    {
        foreach (var item in speakers)
        {
            item.PlaysAnyOfOurs = item.PlayingSource is not null || item.PlaysReleasedStream;
            item.PlaysOurStream = item.PlayingSource is not null && item.PlayingSource == source;
            if (item.PlayingSource is { } playing && streams.FirstOrDefault(stream => stream.Id == playing.Stream?.Id) is { } stream)
            {
                item.State = $"📡 {playing.Name} · {stream.Title ?? stream.Name}";
                item.Artist = stream.Artist;
            }
        }
    }

    /// <summary>The choices under "On this PC": silent (not for Spotify), this PC, and the other outputs of this PC.</summary>
    private void BuildLocalChoices()
    {
        if (source is null)
        {
            return;
        }

        buildingChoices = true;
        try
        {
            var chosen = Chosen(source);
            if (!source.CanBeSilent && chosen.Local == LocalTarget.Silent)
            {
                chosen.Local = LocalTarget.ThisPc;
            }

            localChoices.Clear();
            if (source.CanBeSilent)
            {
                localChoices.Add(new LocalChoice(LocalTarget.Silent, "Silent here", "Only on the speakers", "Muted on this PC while the speakers play it"));
            }

            var defaultOutput = outputs.FirstOrDefault(output => output.IsDefault);
            localChoices.Add(new LocalChoice(LocalTarget.ThisPc, "This PC", defaultOutput?.Name ?? "The default output of Windows",
                "Plays here as usual, on the output Windows uses by default"));
            foreach (var output in outputs.Where(output => !output.IsDefault).OrderByDescending(output => output.IsBluetooth).ThenBy(output => output.Name))
            {
                localChoices.Add(new LocalChoice(output.Id, output.Name,
                    output.IsBluetooth ? (output.Connected ? "Bluetooth" : "Bluetooth · connects when chosen") : null,
                    source.CanBeSilent ? "BrowseDesk plays it on this output; the page itself is silent here" : "Windows sends the app to this output"));
            }

            if (LocalTarget.IsDevice(chosen.Local) && localChoices.All(choice => choice.Id != chosen.Local) && engineUp)
            {
                localChoices.Add(new LocalChoice(chosen.Local, "An output that is not here now", "Paired before; turn it on or pair it again", null));
            }

            foreach (var choice in localChoices)
            {
                choice.IsChecked = choice.Id == chosen.Local;
            }
        }
        finally
        {
            buildingChoices = false;
        }
    }

    private void SetEngineUp(bool up)
    {
        engineUp = up;
        EngineState.Text = up ? "● Ready" : "Audio engine not running";
        EngineState.Foreground = (System.Windows.Media.Brush)FindResource(up ? "App.Success" : "App.Danger");
        StartEngine.Visibility = up ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateButtons()
    {
        ShowSummaries();
        var chosen = source is null ? null : Chosen(source);
        Scan.IsEnabled = engineUp;
        Connect.IsEnabled = engineUp && source is { CanConnect: true } && chosen is not null
            && (TickedHere().Any() || LocalTarget.IsDevice(chosen.Local));
        ShowDampened();
        Connect.Content = source?.IsConnected == true ? "Connect selected" : "Connect";
        Pause.IsEnabled = source is { CanConnect: true };
        DisconnectAll.IsEnabled = source?.IsConnected == true;
    }

    private void Say(string text, bool error)
    {
        Message.Text = text;
        Message.Foreground = (System.Windows.Media.Brush)FindResource(error ? "App.Danger" : "App.Success");
    }

    private async void OnStartEngine(object sender, RoutedEventArgs e)
    {
        StartEngine.IsEnabled = false;
        Say(string.Empty, false);
        await StartEngineAsync();
        StartEngine.IsEnabled = true;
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
        catch (AudioEngineException exception)
        {
            Say(exception.Message, true);
        }
        finally
        {
            Scan.Content = "Scan";
            Scan.IsEnabled = engineUp;
        }
    }

    private void OnSpeakerTicked(object sender, RoutedEventArgs e)
    {
        if (source is null)
        {
            return;
        }

        // A speaker unticked while it plays this source is released: it plays on, and Pause, Disconnect or a new
        // station from now on only reach the speakers that are still ticked.
        if ((sender as FrameworkElement)?.DataContext is SpeakerItem { IsSelected: false } unticked && unticked.PlayingSource == source)
        {
            source.Release(unticked.Id);
            unticked.PlayingSource = null;
            ShowSpeakerStates();
            Say($"{unticked.Name} plays on by itself; what you do here now only reaches the ticked speakers.", false);
        }
        else if ((sender as FrameworkElement)?.DataContext is SpeakerItem { IsSelected: true } ticked && ticked.PlayingSource == source)
        {
            source.Reclaim(ticked.Id);
        }

        Chosen(source).Speakers = [.. speakers.Where(item => item.IsSelected).Select(item => item.Id)];
        Remember(source);
        UpdateButtons();
    }

    /// <summary>The outputs of a source: a tab's own, or the app's.</summary>
    private AppOutputs Chosen(AudioSource shown) => shown.OwnOutputs ?? settings.OutputsFor(shown.App);

    /// <summary>
    /// An output belongs to one source at a time. Before <paramref name="taker"/> starts on these speakers or this device
    /// of this PC, every other source lets go of them: it forgets the speakers, a device goes back to silent, and a
    /// stream left with nothing to play on is disconnected.
    /// </summary>
    private async Task ReleaseFromOthersAsync(AudioSource taker, IReadOnlyCollection<string> takenSpeakers, string local)
    {
        var device = LocalTarget.IsDevice(local) ? local : null;
        foreach (var other in allSources().Where(each => each != taker && each.IsConnected))
        {
            var outputs = Chosen(other);
            var released = false;
            foreach (var speaker in takenSpeakers.Where(id => other.Stream?.Speakers?.Contains(id) == true || outputs.Speakers.Contains(id)))
            {
                other.Forget(speaker);
                outputs.Speakers.Remove(speaker);
                released = true;
            }

            if (device is not null && outputs.Local == device)
            {
                outputs.Local = other.CanBeSilent ? LocalTarget.Silent : LocalTarget.ThisPc;
                await other.SetLocalAsync(outputs.Local);
                released = true;
            }

            if (!released)
            {
                continue;
            }

            if (outputs.Speakers.Count == 0 && !LocalTarget.IsDevice(outputs.Local))
            {
                await other.DisconnectAsync();
            }

            save();
        }
    }

    /// <summary>Saves a change. A tab's outputs also become the ones a new tab starts with (the last used).</summary>
    private void Remember(AudioSource changed)
    {
        if (changed.OwnOutputs is { } own)
        {
            settings.Outputs[changed.App] = own.Copy();
        }

        save();
    }

    private async void OnLocalChosen(object sender, RoutedEventArgs e)
    {
        if (buildingChoices || source is null || (sender as FrameworkElement)?.DataContext is not LocalChoice choice)
        {
            return;
        }

        var chosen = Chosen(source);
        if (chosen.Local == choice.Id)
        {
            return;
        }

        chosen.Local = choice.Id;
        Remember(source);
        UpdateButtons();

        // There is no Connect button for this PC: an output of this PC is used at once, and This PC again ends a stream
        // that only played here. Silent only matters next to speakers.
        var current = source;
        var onSpeakers = current.Stream?.Speakers is { Length: > 0 };
        try
        {
            if (!current.IsConnected)
            {
                if (LocalTarget.IsDevice(choice.Id) && engineUp && current.CanConnect)
                {
                    Say("Connecting…", false);
                    await ReleaseFromOthersAsync(current, [], choice.Id);
                    await current.ConnectAsync([], choice.Id);
                    Say($"{current.Name} plays on {choice.Label} now.", false);
                    await RefreshAsync();
                }
                else
                {
                    // Silent here mutes a tab at once, also without speakers; This PC makes it sound again.
                    await current.SetLocalAsync(choice.Id);
                }

                return;
            }

            if (choice.Id == LocalTarget.ThisPc && !onSpeakers)
            {
                await current.DisconnectAsync();
                Say($"{current.Name} plays on this PC as usual again.", false);
                await RefreshAsync();
                return;
            }

            await ReleaseFromOthersAsync(current, [], choice.Id);
            await current.SetLocalAsync(choice.Id);
            Say(choice.Id switch
            {
                LocalTarget.Silent => $"{current.Name} is silent on this PC now.",
                LocalTarget.ThisPc => $"{current.Name} plays on this PC as usual again.",
                _ => $"{current.Name} plays on {choice.Label} now.",
            }, false);
        }
        catch (Exception exception) when (exception is AudioEngineException or InvalidOperationException or System.Net.WebSockets.WebSocketException)
        {
            Say(exception.Message, true);
        }
    }

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        if (source is not { } current)
        {
            return;
        }

        Connect.IsEnabled = false;
        Say("Connecting…", false);
        var chosen = Chosen(current);
        try
        {
            var chosenSpeakers = TickedHere().Select(item => item.Id).ToArray();
            await ReleaseFromOthersAsync(current, chosenSpeakers, chosen.Local);
            var results = await current.ConnectAsync(chosenSpeakers, chosen.Local);
            var failed = results.Where(result => !result.Ok).ToList();
            string Names(IEnumerable<string> ids) => string.Join(", ", ids.Select(id => speakers.FirstOrDefault(item => item.Id == id)?.Name ?? id));
            var here = chosen.Local switch
            {
                LocalTarget.Silent => $" {current.Name} is silent on this PC.",
                LocalTarget.ThisPc => string.Empty,
                var device => $" On this PC it plays on {localChoices.FirstOrDefault(choice => choice.Id == device)?.Label ?? "the chosen output"}.",
            };

            Say(failed.Count > 0
                ? $"Could not connect {Names(failed.Select(result => result.Id))}: {failed[0].Message}"
                : (results.Count > 0 ? $"Streaming to {Names(results.Select(result => result.Id))}." : "Connected.")
                    + (current.ConnectNote is { } note ? " " + note : string.Empty) + here,
                failed.Count > 0);
        }
        catch (Exception exception) when (exception is AudioEngineException or InvalidOperationException or System.Net.WebSockets.WebSocketException)
        {
            Say(exception.Message, true);
        }

        await RefreshAsync();
    }

    private async void OnPause(object sender, RoutedEventArgs e)
    {
        if (source is null)
        {
            return;
        }

        try
        {
            Pause.Content = await source.TogglePauseAsync() ? "Play" : "Pause";
        }
        catch (InvalidOperationException exception)
        {
            Say(exception.Message, true);
        }
    }

    private async void OnDisconnectAll(object sender, RoutedEventArgs e)
    {
        if (source is null)
        {
            return;
        }

        await source.DisconnectAsync();
        Say($"Disconnected. {source.Name} plays on this PC as usual again.", false);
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
            item.PlayingSource?.Forget(item.Id);
            await client.StopSpeakerAsync(item.Id);
            Say($"{item.Name} disconnected.", false);
        }
        catch (AudioEngineException exception)
        {
            Say(exception.Message, true);
        }

        await RefreshAsync();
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
            await ChooseVolumeAsync(item);
        }
    }

    private async void OnVolumeClicked(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SpeakerItem { IsDraggingVolume: false } item)
        {
            await ChooseVolumeAsync(item);
        }
    }

    /// <summary>The volumes under a speaker's percentage, to pick in one click.</summary>
    internal static readonly int[] QuickVolumes = [0, 5, 10, 15, 20, 25, 30, 35];

    private void OnVolumeMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SpeakerItem item } button)
        {
            return;
        }

        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        foreach (var volume in QuickVolumes)
        {
            var choice = new MenuItem { Header = $"{volume}%", IsCheckable = true, IsChecked = Math.Round(item.Volume) == volume };
            choice.Click += async (_, _) =>
            {
                item.Volume = volume;
                await ChooseVolumeAsync(item);
            };
            menu.Items.Add(choice);
        }

        button.ContextMenu = menu;
        menu.IsOpen = true;
    }

    /// <summary>A volume chosen with the slider or the quick choices ends Dempen for that speaker: the chosen volume stays.</summary>
    private async Task ChooseVolumeAsync(SpeakerItem item)
    {
        dampener?.Forget(item.Id);
        ShowDampened();
        await SetVolumeAsync(item, item.Volume / 100, null);
    }

    /// <summary>The speakers Dempen works on: those that answer, without the Google groups (their members are turned down).</summary>
    private List<SpeakerItem> DampenableSpeakers() => [.. speakers.Where(item => item is { CanDampen: true, IsReachable: true })];

    private bool AllDampened(IEnumerable<SpeakerItem> items) => dampener?.AllDampened([.. items.Select(item => item.Id)]) == true;

    private void ShowDampened()
    {
        foreach (var item in speakers)
        {
            item.IsDampened = dampener?.IsDampened(item.Id) == true;
        }

        var reachable = DampenableSpeakers();
        var all = AllDampened(reachable);
        DampenAll.IsEnabled = engineUp && reachable.Count > 0;
        DampenAll.IsChecked = all;
        DampenAllText.Text = all ? "Dempen is on · click to undo" : "Dempen";
    }

    private async void OnDampenAll(object sender, RoutedEventArgs e)
    {
        var reachable = DampenableSpeakers();
        await DampenAsync(reachable, !AllDampened(reachable));
    }

    private async void OnDampenSpeaker(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { DataContext: SpeakerItem item } button)
        {
            await DampenAsync([item], !item.IsDampened);

            // The click flipped the button itself; show what really happened, also when nothing changed.
            button.GetBindingExpression(ToggleButton.IsCheckedProperty)?.UpdateTarget();
        }
    }

    private async Task DampenAsync(IReadOnlyList<SpeakerItem> items, bool dampened)
    {
        if (dampener is not { } volumes)
        {
            return;
        }

        // At the same time, and one that doesn't answer must not keep the others loud.
        var failures = await Task.WhenAll(items.Select(async item =>
        {
            try
            {
                await volumes.SetAsync(item.Id, dampened);
                return null;
            }
            catch (AudioEngineException exception)
            {
                return $"{item.Name}: {exception.Message}";
            }
        }));
        ShowDampened();
        var failed = failures.OfType<string>().ToList();
        Say(failed.Count > 0 ? string.Join(" ", failed)
            : dampened ? "Dempen is on. Click it again to go back to how it was." : "Back to the volume from before.", failed.Count > 0);
        await Task.WhenAll(items.Select(RefreshSpeakerAsync));
        ShowSpeakerStates();
    }

    private async Task SetVolumeAsync(SpeakerItem item, double? level, bool? muted)
    {
        try
        {
            var status = await client.SetVolumeAsync(item.Id, level, muted);
            item.Muted = status.Muted;
            item.Volume = Math.Round(status.Volume * 100);
        }
        catch (AudioEngineException exception)
        {
            Say(exception.Message, true);
        }
    }
}
