using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BrowseDesk.App.Services;
using BrowseDesk.Audio;
using BrowseDesk.Core;
using BrowseDesk.Core.MiniStream;
using BrowseDesk.Core.Outputs;
using BrowseDesk.Core.Radio;
using BrowseDesk.Core.Updates;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace BrowseDesk.App.Views;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<BrowserTab> tabs = [];
    private readonly AppPaths paths;
    private readonly BrowserSettings settings;
    private readonly string? smokeFolder;
    private readonly IReadOnlyList<string> startUrls;
    private readonly ExtensionManager extensions;
    private readonly ObservableCollection<Favorite> favorites;
    private readonly HistoryStore history;
    private HistoryWindow? historyWindow;
    private CoreWebView2Environment? environment;
    private readonly AudioEngine audioEngine;
    private readonly AudioEngineClient audioClient;
    private readonly RadioPlayer radioPlayer = new();
    private Updater? updater;
    private bool restartForUpdate;
    private readonly SpotifyMedia spotifyMedia = new();
    private readonly System.Windows.Threading.DispatcherTimer spotifyTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private TabSource? radioSource;
    private SpotifySource? spotifySource;
    private bool closing;
    private bool restartAfterClose;
    private WindowState stateBeforeFullScreen;

    public MainWindow(AppPaths paths, BrowserSettings settings, string? smokeFolder, IReadOnlyList<string> startUrls)
    {
        this.paths = paths;
        this.settings = settings;
        this.smokeFolder = smokeFolder;
        this.startUrls = startUrls;
        audioEngine = new AudioEngine(paths.Audio);
        audioClient = AudioEngineClient.Create(audioEngine.Address, audioEngine.Key);
        extensions = new ExtensionManager(paths, new HttpClient { Timeout = TimeSpan.FromMinutes(2) });

        history = new HistoryStore(paths.History);
        favorites = new ObservableCollection<Favorite>(settings.Favorites);
        favorites.CollectionChanged += (_, _) =>
        {
            settings.Favorites = [.. favorites];
            SaveSettings();
            NoFavorites.Visibility = favorites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateStar();
        };

        InitializeComponent();
        Title = AppVersion.AppName;
        Tabs.ItemsSource = tabs;
        FavoritesBar.ItemsSource = favorites;
        NoFavorites.Visibility = favorites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowWebChrome();
        OutputsToggle.IsChecked = settings.MiniStreamPanelOpen;
        ShowOutputs(settings.MiniStreamPanelOpen);

        AddShortcut(Key.T, ModifierKeys.Control, () => _ = NewTabAsync(settings.HomePage));
        AddShortcut(Key.W, ModifierKeys.Control, () => { if (Current is { } tab) _ = CloseTabAsync(tab); });
        AddShortcut(Key.L, ModifierKeys.Control, () => { Address.Focus(); Address.SelectAll(); });
        AddShortcut(Key.Tab, ModifierKeys.Control, () => SelectRelative(1));
        AddShortcut(Key.Tab, ModifierKeys.Control | ModifierKeys.Shift, () => SelectRelative(-1));
        AddShortcut(Key.F5, ModifierKeys.None, () => Current?.Core?.Reload());
        AddShortcut(Key.Left, ModifierKeys.Alt, () => OnBack(this, new RoutedEventArgs()));
        AddShortcut(Key.Right, ModifierKeys.Alt, () => OnForward(this, new RoutedEventArgs()));
        AddShortcut(Key.M, ModifierKeys.Control | ModifierKeys.Shift, () => OutputsToggle.IsChecked = OutputsToggle.IsChecked != true);
        AddShortcut(Key.D, ModifierKeys.Control, () => OnStar(this, new RoutedEventArgs()));
        AddShortcut(Key.B, ModifierKeys.Control | ModifierKeys.Shift, ToggleFavoritesBar);
        AddShortcut(Key.H, ModifierKeys.Control, ShowHistory);
        AddShortcut(Key.D1, ModifierKeys.Control, () => SelectApp(AudioApps.Web));
        AddShortcut(Key.D2, ModifierKeys.Control, () => SelectApp(AudioApps.Radio));
        AddShortcut(Key.D3, ModifierKeys.Control, () => SelectApp(AudioApps.Spotify));

        Loaded += async (_, _) => await StartAsync();
    }

    public BrowserTab? Current => Tabs.SelectedItem as BrowserTab;

    internal IReadOnlyList<BrowserTab> OpenTabs => tabs;

    internal ExtensionManager Extensions => extensions;

    internal HistoryStore History => history;

    /// <summary>For the smoke run: opens the history window and returns it.</summary>
    internal HistoryWindow OpenHistory()
    {
        ShowHistory();
        return historyWindow!;
    }

    private async Task StartAsync()
    {
        // Autoplay without a click, so MiniStream's capture can start; extensions enabled (WebView2 runtime 118+).
        var arguments = "--autoplay-policy=no-user-gesture-required" + (smokeFolder is null ? string.Empty : " --disable-gpu");
        environment = await CoreWebView2Environment.CreateAsync(null, paths.Profile, new CoreWebView2EnvironmentOptions(arguments) { AreBrowserExtensionsEnabled = true });

        var restoring = startUrls.Count == 0 && settings.OpenTabs.Count > 0 && smokeFolder is null;
        var urls = startUrls.Count > 0 ? startUrls : restoring ? settings.OpenTabs : [settings.HomePage];
        for (var index = 0; index < urls.Count; index++)
        {
            // Each tab comes back with its own outputs.
            var outputs = restoring ? settings.OpenTabOutputs.ElementAtOrDefault(index) : null;
            await NewTabAsync(AddressInput.ToUrl(urls[index], settings.SearchTemplate), select: false, outputs);
        }

        Tabs.SelectedIndex = Math.Clamp(startUrls.Count > 0 ? 0 : settings.SelectedTab, 0, tabs.Count - 1);
        StartApps();

        if (smokeFolder is not null)
        {
            await new SmokeRun(this, smokeFolder, paths).RunAsync();
            return;
        }

        // Updates from GitHub: looked for now and every six hours, installed when BrowseDesk closes.
        updater = new Updater(UpdateClient.Create(), paths);
        updater.ReadyChanged += () => Dispatcher.BeginInvoke(ShowUpdate);
        updater.Start(() => settings.AutoUpdate);

        try
        {
            await extensions.EnsureUBlockLiteAsync(tabs[0].Core.Profile, settings);
            SaveSettings();
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or IOException or InvalidDataException or TaskCanceledException)
        {
            paths.Write("Installing uBlock Origin Lite: " + exception.Message);
        }
    }

    internal async Task<BrowserTab> NewTabAsync(string url, bool select = true, AppOutputs? outputs = null)
    {
        var tab = await CreateTabAsync(outputs);
        if (select)
        {
            Tabs.SelectedItem = tab;
        }

        tab.Navigate(url);

        return tab;
    }

    /// <param name="outputs">The tab's outputs; null: a copy of the last used ones.</param>
    private async Task<BrowserTab> CreateTabAsync(AppOutputs? outputs = null)
    {
        // A new tab starts with the speakers used last, but sounds on this PC: a new tab that is silent would seem broken.
        if (outputs is null)
        {
            outputs = settings.OutputsFor(AudioApps.Web).Copy();
            if (outputs.Local == LocalTarget.Silent)
            {
                outputs.Local = LocalTarget.ThisPc;
            }

            // A speaker another tab or app plays on is not ticked here: connecting this tab would take it away.
            var inUse = tabs.Select(other => other.Source).OfType<AudioSource>().Append(radioSource).Append(spotifySource)
                .OfType<AudioSource>().Where(source => source.IsConnected).SelectMany(source => source.ControlledSpeakers).ToHashSet();
            outputs.Speakers.RemoveAll(inUse.Contains);
        }

        var tab = new BrowserTab { BlockYouTubeMixes = settings.BlockYouTubeMixes, Outputs = outputs };
        tab.Source = new TabSource(AudioApps.Web, "This tab", () => tab, () => tab.Title, audioClient, tab.Outputs);
        tab.Source.PropertyChanged += OnSourceConnectedChanged;
        tab.View.Visibility = Visibility.Hidden;
        BrowserHost.Children.Add(tab.View);
        tabs.Add(tab);
        await tab.InitializeAsync(environment!);
        tab.Core.Profile.PreferredColorScheme = ThemeService.ColorSchemeFor(settings.Theme);
        await tab.SetKeepYouTubePlayingAsync(settings.KeepYouTubePlaying);
        await tab.SetSkipYouTubeRepeatsAsync(settings.SkipYouTubeRepeats);

        // A tab restored as "Silent here" is muted before its page can play.
        tab.Source.ApplySilence();

        tab.Core.NewWindowRequested += OnNewWindowRequested;
        tab.Core.ContainsFullScreenElementChanged += (_, _) => SetFullScreen(tab.Core.ContainsFullScreenElement);
        tab.Core.HistoryChanged += (_, _) => UpdateToolbar();
        tab.PropertyChanged += OnTabChanged;

        // BrowseDesk's own history: a visit when a page has loaded, its title once the page has set it.
        tab.Core.NavigationCompleted += (_, e) =>
        {
            if (e.IsSuccess)
            {
                RecordHistory(() => history.Visit(tab.Core.Source, tab.Core.DocumentTitle));
            }
        };
        tab.Core.DocumentTitleChanged += (_, _) => RecordHistory(() => history.UpdateTitle(tab.Core.Source, tab.Core.DocumentTitle));

        return tab;
    }

    internal async Task CloseTabAsync(BrowserTab tab)
    {
        if (tab.Source is { IsConnected: true } source)
        {
            await source.DisconnectAsync();
        }

        var index = tabs.IndexOf(tab);
        tabs.Remove(tab);
        BrowserHost.Children.Remove(tab.View);
        tab.PropertyChanged -= OnTabChanged;
        tab.View.Dispose();

        // The last tab closed: the app stays open with a new tab on the start page (the window's X closes the app).
        if (tabs.Count == 0)
        {
            await NewTabAsync(settings.HomePage);
            return;
        }

        Tabs.SelectedIndex = Math.Min(index, tabs.Count - 1);
    }

    private async void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        // Links that open a new window (target=_blank, window.open, "Open link in new tab") open a tab instead.
        var deferral = e.GetDeferral();
        try
        {
            var tab = await CreateTabAsync();
            e.NewWindow = tab.Core;
            e.Handled = true;
            Tabs.SelectedItem = tab;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void OnTabSelected(object sender, SelectionChangedEventArgs e)
    {
        foreach (var tab in tabs)
        {
            tab.View.Visibility = tab == Current ? Visibility.Visible : Visibility.Hidden;
        }

        UpdateToolbar();
        OnWebChanged(tabSwitched: true);
    }

    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender == Current)
        {
            UpdateToolbar();
            OnWebChanged();
        }
    }

    private void UpdateToolbar()
    {
        var tab = Current;
        Title = tab is null ? AppVersion.AppName : $"{tab.Title} - {AppVersion.AppName}";
        if (!Address.IsKeyboardFocusWithin)
        {
            Address.Text = AddressInput.Display(tab?.Url);
        }

        UpdateStar();
        Back.IsEnabled = tab?.View.CanGoBack == true;
        Forward.IsEnabled = tab?.View.CanGoForward == true;
        ReloadGlyph.Text = tab?.IsLoading == true ? "" : "";
    }

    private void SelectRelative(int step)
    {
        if (tabs.Count > 0)
        {
            Tabs.SelectedIndex = (Tabs.SelectedIndex + step + tabs.Count) % tabs.Count;
        }
    }

    private void OnTabHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Middle click closes a tab, as in other browsers.
        if (e.ChangedButton == MouseButton.Middle && (sender as FrameworkElement)?.DataContext is BrowserTab tab)
        {
            _ = CloseTabAsync(tab);
            e.Handled = true;
        }
    }

    private void OnCloseTab(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BrowserTab tab)
        {
            _ = CloseTabAsync(tab);
        }
    }

    private void OnNewTab(object sender, RoutedEventArgs e) => _ = NewTabAsync(settings.HomePage);

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (Current?.View.CanGoBack == true)
        {
            Current.View.GoBack();
        }
    }

    private void OnForward(object sender, RoutedEventArgs e)
    {
        if (Current?.View.CanGoForward == true)
        {
            Current.View.GoForward();
        }
    }

    private void OnReload(object sender, RoutedEventArgs e)
    {
        if (Current?.IsLoading == true)
        {
            Current.Core.Stop();
        }
        else
        {
            Current?.Core.Reload();
        }
    }

    private void OnHome(object sender, RoutedEventArgs e) => Current?.Navigate(settings.HomePage);

    private void OnAddressKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Current is { } tab)
        {
            tab.Navigate(AddressInput.ToUrl(Address.Text, settings.SearchTemplate));
            tab.View.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Address.Text = AddressInput.Display(Current?.Url);
            Current?.View.Focus();
            e.Handled = true;
        }
    }

    private void OnAddressFocused(object sender, KeyboardFocusChangedEventArgs e) => Address.SelectAll();

    private void OnAddressMouseDown(object sender, MouseButtonEventArgs e)
    {
        // The first click selects the whole address, like other browsers; later clicks place the caret.
        if (!Address.IsKeyboardFocusWithin)
        {
            Address.Focus();
            e.Handled = true;
        }
    }

    private void OnOutputsToggled(object sender, RoutedEventArgs e)
    {
        settings.MiniStreamPanelOpen = OutputsToggle.IsChecked == true;
        ShowOutputs(settings.MiniStreamPanelOpen);
        SaveSettings();
    }

    private void ShowOutputs(bool show)
    {
        Outputs.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Splitter.Visibility = Outputs.Visibility;
        PanelColumn.Width = show ? new GridLength(Math.Max(PanelColumn.ActualWidth, 340)) : new GridLength(0);
    }


    internal BrowserSettings Settings => settings;

    internal TabSource RadioSource => radioSource!;

    internal SpotifySource SpotifySource => spotifySource!;

    internal RadioPlayer Radio => radioPlayer;

    /// <summary>
    /// The apps on the left (web browser, radio, Spotify), each with its own outputs on the right. In the smoke run
    /// nothing reaches the audio engine, the speakers or the station directory.
    /// </summary>
    private void StartApps()
    {
        var connect = smokeFolder is null;
        radioSource = new TabSource(AudioApps.Radio, "Radio", () => radioPlayer.Station is null ? null : radioPlayer.Tab, () => radioPlayer.NowPlaying, audioClient);
        spotifySource = new SpotifySource(spotifyMedia, audioClient);
        radioPlayer.PropertyChanged += (_, _) => radioSource.RaiseNowPlaying();
        spotifyMedia.PropertyChanged += (_, _) => spotifySource.RaiseNowPlaying();

        radioSource.PropertyChanged += OnSourceConnectedChanged;
        spotifySource.PropertyChanged += OnSourceConnectedChanged;

        // The web browser shows the selected tab's outputs: every tab has its own.
        Outputs.Initialize(settings, audioClient,
            app => app switch
            {
                AudioApps.Radio => radioSource,
                AudioApps.Spotify => spotifySource,
                _ => Current?.Source,
            },
            () => tabs.Select(tab => tab.Source).OfType<AudioSource>().Append(radioSource).Append(spotifySource),
            SaveSettings,
            connect,
            audioEngine.StartAsync);
        RadioView.Initialize(settings, SaveSettings, radioPlayer, connect ? RadioBrowserClient.Create() : null,
            station => radioPlayer.PlayAsync(station, environment!, PlayerHost, muted: !connect),
            StopRadioAsync,
            () => radioSource.TogglePauseAsync());
        SpotifyView.Initialize(spotifyMedia);

        spotifyTimer.Tick += async (_, _) => await spotifyMedia.RefreshAsync();
        spotifyTimer.Start();
        _ = spotifyMedia.RefreshAsync();

        SelectApp(AudioApps.All.Contains(settings.SelectedApp) ? settings.SelectedApp : AudioApps.Web);
    }

    /// <summary>Shows an app: its view in the middle and its outputs on the right.</summary>
    internal void SelectApp(string app)
    {
        if (radioSource is null)
        {
            return;
        }

        if (settings.SelectedApp != app)
        {
            settings.SelectedApp = app;
            SaveSettings();
        }

        WebApp.IsChecked = app == AudioApps.Web;
        RadioApp.IsChecked = app == AudioApps.Radio;
        SpotifyApp.IsChecked = app == AudioApps.Spotify;

        ShowWebChrome();
        BrowserHost.Visibility = app == AudioApps.Web ? Visibility.Visible : Visibility.Hidden;
        RadioView.Visibility = app == AudioApps.Radio ? Visibility.Visible : Visibility.Hidden;
        SpotifyView.Visibility = app == AudioApps.Spotify ? Visibility.Visible : Visibility.Hidden;
        Outputs.ShowApp(app);

        if (app == AudioApps.Radio)
        {
            _ = RadioView.ShownAsync();
        }
        else if (app == AudioApps.Spotify)
        {
            _ = spotifyMedia.RefreshAsync();
        }
    }

    private void OnAppChosen(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string app })
        {
            SelectApp(app);
        }
    }

    /// <summary>The tab row, toolbar and favorites bar belong to the web browser.</summary>
    private void ShowWebChrome()
    {
        var web = settings.SelectedApp == AudioApps.Web && WindowStyle != WindowStyle.None;
        TabRow.Visibility = Toolbar.Visibility = web ? Visibility.Visible : Visibility.Collapsed;
        FavoritesRow.Visibility = web && settings.FavoritesBarVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Another tab is shown (its own outputs show), or the shown tab's title changed.</summary>
    private void OnWebChanged(bool tabSwitched = false)
    {
        Current?.Source?.RaiseNowPlaying();
        if (settings.SelectedApp != AudioApps.Web || radioSource is null)
        {
            return;
        }

        if (tabSwitched)
        {
            Outputs.ShowApp(AudioApps.Web);
        }
        else
        {
            Outputs.OnSourceUpdated();
        }
    }

    private void OnSourceConnectedChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AudioSource.IsConnected))
        {
            Dispatcher.BeginInvoke(ShowLiveApps);
        }
    }

    /// <summary>A green dot on each app that is sent to speakers or another output (for the web browser: any tab).</summary>
    private void ShowLiveApps()
    {
        WebLive.Visibility = tabs.Any(tab => tab.Source?.IsConnected == true) ? Visibility.Visible : Visibility.Collapsed;
        RadioLive.Visibility = radioSource?.IsConnected == true ? Visibility.Visible : Visibility.Collapsed;
        SpotifyLive.Visibility = spotifySource?.IsConnected == true ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Stops the radio: its speakers and outputs stop too.</summary>
    private async Task StopRadioAsync()
    {
        await radioSource!.DisconnectAsync();
        radioPlayer.Stop();
    }

    private async void OnExtensions(object sender, RoutedEventArgs e)
    {
        if (Current is not { } tab)
        {
            return;
        }

        var menu = new ContextMenu { PlacementTarget = ExtensionsButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var installed in await extensions.ListAsync(tab.Core.Profile))
        {
            var item = new MenuItem { Header = installed.Name };
            if (installed.PopupUrl is { } popup)
            {
                item.Items.Add(Command("Open", () => _ = NewTabAsync(popup)));
            }

            if (installed.OptionsUrl is { } options)
            {
                item.Items.Add(Command("Settings", () => _ = NewTabAsync(options)));
            }

            var enabled = new MenuItem { Header = "Enabled", IsCheckable = true, IsChecked = installed.Extension.IsEnabled };
            enabled.Click += async (_, _) => await installed.Extension.EnableAsync(enabled.IsChecked);
            item.Items.Add(enabled);
            item.Items.Add(new Separator());
            item.Items.Add(Command("Remove", async () =>
            {
                if (MessageBox.Show(this, $"Remove {installed.Name}?", "BrowseDesk", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
                {
                    await Attempt(() => extensions.RemoveAsync(installed));
                }
            }));
            menu.Items.Add(item);
        }

        if (menu.Items.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "No extensions yet", IsEnabled = false });
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(Command("Add from the Chrome Web Store…", async () =>
        {
            if (InputDialog.Ask(this, "Add extension", "Paste the extension's Chrome Web Store link (or its id):") is { } link)
            {
                await Attempt(async () => Report(await extensions.AddFromWebStoreAsync(tab.Core.Profile, link, environment!.BrowserVersionString)));
            }
        }));
        menu.Items.Add(Command("Add from a folder…", async () =>
        {
            var dialog = new OpenFolderDialog { Title = "Unpacked extension folder (with manifest.json)" };
            if (dialog.ShowDialog(this) == true)
            {
                await Attempt(async () => Report(await extensions.AddFromPathAsync(tab.Core.Profile, dialog.FolderName)));
            }
        }));
        menu.Items.Add(Command("Add from a .zip or .crx file…", async () =>
        {
            var dialog = new OpenFileDialog { Filter = "Extension packages|*.zip;*.crx" };
            if (dialog.ShowDialog(this) == true)
            {
                await Attempt(async () => Report(await extensions.AddFromPathAsync(tab.Core.Profile, dialog.FileName)));
            }
        }));
        if (settings.UBlockLiteHandled)
        {
            menu.Items.Add(Command("Install uBlock Origin Lite again", async () =>
            {
                settings.UBlockLiteHandled = false;
                await Attempt(() => extensions.EnsureUBlockLiteAsync(tab.Core.Profile, settings));
                SaveSettings();
            }));
        }

        menu.IsOpen = true;
    }

    private void Report(InstalledExtension installed) =>
        MessageBox.Show(this, $"{installed.Name} is installed.", "BrowseDesk", MessageBoxButton.OK, MessageBoxImage.Information);

    private async Task Attempt(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or IOException or InvalidDataException or TaskCanceledException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            paths.Write("Extension: " + exception);
            MessageBox.Show(this, exception.Message, "BrowseDesk", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static MenuItem Command(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>The ⋯ button on the address bar: every setting in one menu (the menu bar has the same in groups).</summary>
    private void OnSettings(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SettingsButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var item in ViewItems().Append(new Separator()).Concat(YouTubeItems()).Append(new Separator()).Concat(UpdateItems()))
        {
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    /// <summary>The menu bar, shown in every app (Radio and Spotify have no address bar): filled each time a menu opens.</summary>
    private void OnMenuBarOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != sender || sender is not MenuItem menu)
        {
            return;
        }

        menu.Items.Clear();
        var items = menu == ViewMenu ? ViewItems() : menu == YouTubeMenu ? YouTubeItems() : UpdateItems();
        foreach (var item in items)
        {
            menu.Items.Add(item);
        }
    }

    private IEnumerable<Control> ViewItems()
    {
        var theme = new MenuItem { Header = "Theme" };
        foreach (var (choice, label) in new[] { (ThemePreference.System, "System (follow Windows)"), (ThemePreference.Light, "Light"), (ThemePreference.Dark, "Dark") })
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = settings.Theme == choice };
            item.Click += (_, _) => ChangeTheme(choice);
            theme.Items.Add(item);
        }

        yield return theme;
        yield return new Separator();
        var history = new MenuItem { Header = "History", InputGestureText = "Ctrl+H" };
        history.Click += (_, _) => ShowHistory();
        yield return history;
        var favoritesBar = new MenuItem { Header = "Show favorites bar", IsCheckable = true, IsChecked = settings.FavoritesBarVisible, InputGestureText = "Ctrl+Shift+B" };
        favoritesBar.Click += (_, _) => ToggleFavoritesBar();
        yield return favoritesBar;
    }

    private IEnumerable<Control> YouTubeItems()
    {
        var mixes = new MenuItem
        {
            Header = "Block YouTube Mixes",
            ToolTip = "Opens YouTube videos without start_radio and the automatic Mix playlist, so YouTube adds no videos of its own",
            IsCheckable = true,
            IsChecked = settings.BlockYouTubeMixes,
        };
        mixes.Click += (_, _) => SetBlockYouTubeMixes(mixes.IsChecked);
        yield return mixes;
        var keepPlaying = new MenuItem
        {
            Header = "Keep YouTube playing",
            ToolTip = "Answers YouTube's \"Video paused. Continue watching?\" so the video plays on without you at the PC",
            IsCheckable = true,
            IsChecked = settings.KeepYouTubePlaying,
        };
        keepPlaying.Click += async (_, _) => await SetKeepYouTubePlayingAsync(keepPlaying.IsChecked);
        yield return keepPlaying;
        var skipRepeats = new MenuItem
        {
            Header = "Skip YouTube repeats",
            ToolTip = "Long music videos that play their tracklist a second time move on to the next video where the songs start over",
            IsCheckable = true,
            IsChecked = settings.SkipYouTubeRepeats,
        };
        skipRepeats.Click += async (_, _) => await SetSkipYouTubeRepeatsAsync(skipRepeats.IsChecked);
        yield return skipRepeats;
    }

    private IEnumerable<Control> UpdateItems()
    {
        var autoUpdate = new MenuItem
        {
            Header = "Update automatically",
            ToolTip = "Looks for new versions on GitHub and installs them when BrowseDesk closes",
            IsCheckable = true,
            IsChecked = settings.AutoUpdate,
        };
        autoUpdate.Click += (_, _) =>
        {
            settings.AutoUpdate = autoUpdate.IsChecked;
            SaveSettings();
            if (settings.AutoUpdate && updater is not null)
            {
                _ = updater.CheckAsync();
            }
        };
        yield return autoUpdate;
        yield return Command($"Check for updates (version {Updater.Current.ToString(3)})", async () =>
        {
            if (updater is null)
            {
                return;
            }

            var result = await updater.CheckAsync();
            if (updater.Ready is null)
            {
                MessageBox.Show(this, result, "BrowseDesk", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        });
    }

    // ---- Updates --------------------------------------------------------------------------------------------------

    private void ShowUpdate()
    {
        if (updater?.Ready is not { } ready)
        {
            UpdateBar.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateText.Text = $"BrowseDesk {ready.Release.Version.ToString(3)} is ready. It installs when you close BrowseDesk; your tabs come back.";
        UpdateBar.Visibility = Visibility.Visible;
    }

    /// <summary>Installs the update now: BrowseDesk closes (stations on the speakers play on) and opens again on the new version.</summary>
    private void OnUpdateNow(object sender, RoutedEventArgs e)
    {
        restartForUpdate = true;
        Close();
    }

    private void OnUpdateLater(object sender, RoutedEventArgs e) => UpdateBar.Visibility = Visibility.Collapsed;

    // ---- Favorites ------------------------------------------------------------------------------------------------

    private void UpdateStar()
    {
        var saved = Current?.Url is { } url && favorites.Any(favorite => favorite.Url == url);
        StarGlyph.Text = saved ? "" : "";
        StarGlyph.Foreground = saved ? (System.Windows.Media.Brush)FindResource("App.Accent") : (System.Windows.Media.Brush)FindResource("App.Text");
        StarButton.ToolTip = saved ? "Remove from favorites (Ctrl+D)" : "Add to favorites (Ctrl+D)";
        StarButton.IsEnabled = Current?.Url is { } address && HistoryStore.IsRecorded(address);
    }

    /// <summary>Adds the current page to the favorites bar, or removes it when it is there already.</summary>
    private void OnStar(object sender, RoutedEventArgs e)
    {
        if (Current is not { Url: { } url } tab || !HistoryStore.IsRecorded(url))
        {
            return;
        }

        if (favorites.FirstOrDefault(favorite => favorite.Url == url) is { } existing)
        {
            favorites.Remove(existing);
        }
        else
        {
            favorites.Add(new Favorite(string.IsNullOrWhiteSpace(tab.Title) ? url : tab.Title, url));
            if (!settings.FavoritesBarVisible)
            {
                ToggleFavoritesBar();
            }
        }
    }

    private void SetBlockYouTubeMixes(bool block)
    {
        settings.BlockYouTubeMixes = block;
        foreach (var tab in tabs)
        {
            tab.BlockYouTubeMixes = block;
        }

        SaveSettings();
    }

    private async Task SetKeepYouTubePlayingAsync(bool keepPlaying)
    {
        settings.KeepYouTubePlaying = keepPlaying;
        SaveSettings();
        foreach (var tab in tabs.ToList())
        {
            await tab.SetKeepYouTubePlayingAsync(keepPlaying);
        }
    }

    private async Task SetSkipYouTubeRepeatsAsync(bool skip)
    {
        settings.SkipYouTubeRepeats = skip;
        SaveSettings();
        foreach (var tab in tabs.ToList())
        {
            await tab.SetSkipYouTubeRepeatsAsync(skip);
        }
    }

    private void ToggleFavoritesBar()
    {
        settings.FavoritesBarVisible = !settings.FavoritesBarVisible;
        ShowWebChrome();
        SaveSettings();
    }

    private static Favorite? FavoriteOf(object sender) => (sender as FrameworkElement)?.DataContext as Favorite;

    /// <summary>A click opens it here; Ctrl+click opens a new tab (a middle click too, see <see cref="OnFavoriteMouseUp"/>).</summary>
    private void OnFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (FavoriteOf(sender) is not { } favorite)
        {
            return;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || Current is null)
        {
            _ = NewTabAsync(favorite.Url);
        }
        else
        {
            Current.Navigate(favorite.Url);
        }
    }

    private void OnFavoriteMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle && FavoriteOf(sender) is { } favorite)
        {
            _ = NewTabAsync(favorite.Url);
            e.Handled = true;
        }
    }

    private void OnFavoriteNewTab(object sender, RoutedEventArgs e)
    {
        if (FavoriteOf(sender) is { } favorite)
        {
            _ = NewTabAsync(favorite.Url);
        }
    }

    private void OnFavoriteRename(object sender, RoutedEventArgs e)
    {
        if (FavoriteOf(sender) is { } favorite && InputDialog.Ask(this, "Rename favorite", "Name on the favorites bar:", favorite.Title) is { } title)
        {
            favorites[favorites.IndexOf(favorite)] = favorite with { Title = title };
        }
    }

    private void OnFavoriteMoveLeft(object sender, RoutedEventArgs e) => MoveFavorite(sender, -1);

    private void OnFavoriteMoveRight(object sender, RoutedEventArgs e) => MoveFavorite(sender, 1);

    private void MoveFavorite(object sender, int step)
    {
        if (FavoriteOf(sender) is { } favorite)
        {
            var index = favorites.IndexOf(favorite);
            var target = Math.Clamp(index + step, 0, favorites.Count - 1);
            if (target != index)
            {
                favorites.Move(index, target);
            }
        }
    }

    private void OnFavoriteRemove(object sender, RoutedEventArgs e)
    {
        if (FavoriteOf(sender) is { } favorite)
        {
            favorites.Remove(favorite);
        }
    }

    // ---- History --------------------------------------------------------------------------------------------------

    private void ShowHistory()
    {
        if (historyWindow is { IsLoaded: true })
        {
            historyWindow.Activate();
            return;
        }

        historyWindow = new HistoryWindow(history, (url, newTab) =>
        {
            if (newTab || Current is null)
            {
                _ = NewTabAsync(url);
            }
            else
            {
                Current.Navigate(url);
            }
        }) { Owner = this };
        historyWindow.Show();
    }

    private void RecordHistory(Action record)
    {
        try
        {
            record();
        }
        catch (IOException exception)
        {
            paths.Write("History: " + exception.Message);
        }
    }

    /// <summary>
    /// Pages follow a new theme at once (sites with a dark version switch over); BrowseDesk's own window needs a
    /// restart, since its styles build on the Fluent theme that is active when they load (as in the other desk tools).
    /// </summary>
    private void ChangeTheme(ThemePreference choice)
    {
        if (choice == settings.Theme)
        {
            return;
        }

        settings.Theme = choice;
        SaveSettings();
        if (tabs.FirstOrDefault()?.Core?.Profile is { } profile)
        {
            profile.PreferredColorScheme = ThemeService.ColorSchemeFor(choice);
        }

        if (ThemeService.Differs(choice)
            && MessageBox.Show(this, "Restart BrowseDesk now to switch its window to the new theme? Your tabs come back.", "BrowseDesk",
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            restartAfterClose = true;
            Close();
        }
    }

    private void SetFullScreen(bool fullScreen)
    {
        AppStrip.Visibility = fullScreen ? Visibility.Collapsed : Visibility.Visible;
        if (fullScreen)
        {
            stateBeforeFullScreen = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            ShowOutputs(false);
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = stateBeforeFullScreen;
            ShowOutputs(settings.MiniStreamPanelOpen);
        }

        ShowWebChrome();
    }

    private void AddShortcut(Key key, ModifierKeys modifiers, Action action)
    {
        var command = new RoutedCommand();
        CommandBindings.Add(new CommandBinding(command, (_, _) => action()));
        InputBindings.Add(new KeyBinding(command, key, modifiers));
    }

    private void SaveSettings()
    {
        if (smokeFolder is not null)
        {
            return;
        }

        try
        {
            settings.Save(paths.Settings);
        }
        catch (IOException exception)
        {
            paths.Write("Saving settings: " + exception.Message);
        }
    }

    protected override async void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (closing)
        {
            return;
        }

        // Stop every app's streams first, so the speakers stop, the audio engine ends the streams and Spotify goes back to its output.
        e.Cancel = true;
        closing = true;
        var kept = tabs.Where(tab => tab.Url is { } url && url != "about:blank").ToList();
        settings.OpenTabs = [.. kept.Select(tab => tab.Url!)];
        settings.OpenTabOutputs = [.. kept.Select(tab => tab.Outputs)];
        settings.SelectedTab = Math.Max(0, Tabs.SelectedIndex);
        SaveSettings();
        await Outputs.DisconnectEverythingAsync();
        try
        {
            await audioEngine.StopAsync();
        }
        catch (Exception exception)
        {
            // Closing goes on whatever happens: the engine ends with BrowseDesk anyway.
            paths.Write("Stopping the audio engine: " + exception.Message);
        }

        radioPlayer.Dispose();

        // A downloaded update installs now (it waits until BrowseDesk has closed); "Restart now" opens it again after.
        var updating = updater?.InstallOnExit(openAgain: restartForUpdate || restartAfterClose) == true;
        if (restartAfterClose && !updating)
        {
            ThemeService.RestartAfterExit();
        }

        // Closed again only after this Closing event has finished: a Close() inside it (when there was no stream to
        // stop, nothing above waits) is ignored by WPF, which left the window open.
        _ = Dispatcher.BeginInvoke(Close);
    }
}
