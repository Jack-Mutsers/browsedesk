using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BrowseDesk.App.Services;
using BrowseDesk.Core;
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
    private bool closing;
    private bool restartAfterClose;
    private WindowState stateBeforeFullScreen;

    public MainWindow(AppPaths paths, BrowserSettings settings, string? smokeFolder, IReadOnlyList<string> startUrls)
    {
        this.paths = paths;
        this.settings = settings;
        this.smokeFolder = smokeFolder;
        this.startUrls = startUrls;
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
        Tabs.ItemsSource = tabs;
        FavoritesBar.ItemsSource = favorites;
        NoFavorites.Visibility = favorites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FavoritesRow.Visibility = settings.FavoritesBarVisible ? Visibility.Visible : Visibility.Collapsed;
        MiniStreamToggle.IsChecked = settings.MiniStreamPanelOpen;
        ShowMiniStream(settings.MiniStreamPanelOpen);

        AddShortcut(Key.T, ModifierKeys.Control, () => _ = NewTabAsync(settings.HomePage));
        AddShortcut(Key.W, ModifierKeys.Control, () => { if (Current is { } tab) _ = CloseTabAsync(tab); });
        AddShortcut(Key.L, ModifierKeys.Control, () => { Address.Focus(); Address.SelectAll(); });
        AddShortcut(Key.Tab, ModifierKeys.Control, () => SelectRelative(1));
        AddShortcut(Key.Tab, ModifierKeys.Control | ModifierKeys.Shift, () => SelectRelative(-1));
        AddShortcut(Key.F5, ModifierKeys.None, () => Current?.Core?.Reload());
        AddShortcut(Key.Left, ModifierKeys.Alt, () => OnBack(this, new RoutedEventArgs()));
        AddShortcut(Key.Right, ModifierKeys.Alt, () => OnForward(this, new RoutedEventArgs()));
        AddShortcut(Key.M, ModifierKeys.Control | ModifierKeys.Shift, () => MiniStreamToggle.IsChecked = MiniStreamToggle.IsChecked != true);
        AddShortcut(Key.D, ModifierKeys.Control, () => OnStar(this, new RoutedEventArgs()));
        AddShortcut(Key.B, ModifierKeys.Control | ModifierKeys.Shift, ToggleFavoritesBar);
        AddShortcut(Key.H, ModifierKeys.Control, ShowHistory);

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

        var urls = startUrls.Count > 0 ? startUrls : settings.OpenTabs.Count > 0 && smokeFolder is null ? settings.OpenTabs : [settings.HomePage];
        foreach (var url in urls)
        {
            await NewTabAsync(AddressInput.ToUrl(url, settings.SearchTemplate), select: false);
        }

        Tabs.SelectedIndex = Math.Clamp(startUrls.Count > 0 ? 0 : settings.SelectedTab, 0, tabs.Count - 1);
        MiniStream.Initialize(settings, () => Current, SaveSettings, connect: smokeFolder is null);

        if (smokeFolder is not null)
        {
            await new SmokeRun(this, smokeFolder, paths).RunAsync();
            return;
        }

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

    internal async Task<BrowserTab> NewTabAsync(string url, bool select = true)
    {
        var tab = await CreateTabAsync();
        if (select)
        {
            Tabs.SelectedItem = tab;
        }

        tab.Navigate(url);

        return tab;
    }

    private async Task<BrowserTab> CreateTabAsync()
    {
        var tab = new BrowserTab { BlockYouTubeMixes = settings.BlockYouTubeMixes };
        tab.View.Visibility = Visibility.Hidden;
        BrowserHost.Children.Add(tab.View);
        tabs.Add(tab);
        await tab.InitializeAsync(environment!);
        tab.Core.Profile.PreferredColorScheme = ThemeService.ColorSchemeFor(settings.Theme);
        await tab.SetKeepYouTubePlayingAsync(settings.KeepYouTubePlaying);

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

    private async Task CloseTabAsync(BrowserTab tab)
    {
        if (tab == MiniStream.StreamingTab)
        {
            await MiniStream.StopStreamingAsync();
        }

        var index = tabs.IndexOf(tab);
        tabs.Remove(tab);
        BrowserHost.Children.Remove(tab.View);
        tab.PropertyChanged -= OnTabChanged;
        tab.View.Dispose();

        if (tabs.Count == 0)
        {
            Close();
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
        MiniStream.OnActiveTabChanged();
    }

    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender == Current)
        {
            UpdateToolbar();
            MiniStream.OnActiveTabChanged();
        }
    }

    private void UpdateToolbar()
    {
        var tab = Current;
        Title = tab is null ? "BrowseDesk" : $"{tab.Title} - BrowseDesk";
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

    private void OnMiniStreamToggled(object sender, RoutedEventArgs e)
    {
        settings.MiniStreamPanelOpen = MiniStreamToggle.IsChecked == true;
        ShowMiniStream(settings.MiniStreamPanelOpen);
        SaveSettings();
    }

    private void ShowMiniStream(bool show)
    {
        MiniStream.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Splitter.Visibility = MiniStream.Visibility;
        PanelColumn.Width = show ? new GridLength(Math.Max(PanelColumn.ActualWidth, 340)) : new GridLength(0);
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

    private void OnSettings(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SettingsButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var theme = new MenuItem { Header = "Theme" };
        foreach (var (choice, label) in new[] { (ThemePreference.System, "System (follow Windows)"), (ThemePreference.Light, "Light"), (ThemePreference.Dark, "Dark") })
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = settings.Theme == choice };
            item.Click += (_, _) => ChangeTheme(choice);
            theme.Items.Add(item);
        }

        menu.Items.Add(theme);
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = "History", InputGestureText = "Ctrl+H" });
        ((MenuItem)menu.Items[^1]).Click += (_, _) => ShowHistory();
        var favoritesBar = new MenuItem { Header = "Show favorites bar", IsCheckable = true, IsChecked = settings.FavoritesBarVisible, InputGestureText = "Ctrl+Shift+B" };
        favoritesBar.Click += (_, _) => ToggleFavoritesBar();
        menu.Items.Add(favoritesBar);
        var mixes = new MenuItem
        {
            Header = "Block YouTube Mixes",
            ToolTip = "Opens YouTube videos without start_radio and the automatic Mix playlist, so YouTube adds no videos of its own",
            IsCheckable = true,
            IsChecked = settings.BlockYouTubeMixes,
        };
        mixes.Click += (_, _) => SetBlockYouTubeMixes(mixes.IsChecked);
        menu.Items.Add(mixes);
        var keepPlaying = new MenuItem
        {
            Header = "Keep YouTube playing",
            ToolTip = "Answers YouTube's \"Video paused. Continue watching?\" so the video plays on without you at the PC",
            IsCheckable = true,
            IsChecked = settings.KeepYouTubePlaying,
        };
        keepPlaying.Click += async (_, _) => await SetKeepYouTubePlayingAsync(keepPlaying.IsChecked);
        menu.Items.Add(keepPlaying);
        menu.IsOpen = true;
    }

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

    private void ToggleFavoritesBar()
    {
        settings.FavoritesBarVisible = !settings.FavoritesBarVisible;
        FavoritesRow.Visibility = settings.FavoritesBarVisible ? Visibility.Visible : Visibility.Collapsed;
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
        TabRow.Visibility = Toolbar.Visibility = fullScreen ? Visibility.Collapsed : Visibility.Visible;
        FavoritesRow.Visibility = fullScreen || !settings.FavoritesBarVisible ? Visibility.Collapsed : Visibility.Visible;
        if (fullScreen)
        {
            stateBeforeFullScreen = WindowState;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            ShowMiniStream(false);
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            WindowState = stateBeforeFullScreen;
            ShowMiniStream(settings.MiniStreamPanelOpen);
        }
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

        // Stop a MiniStream stream first, so the speakers stop and MiniDesk Audio ends it.
        e.Cancel = true;
        closing = true;
        settings.OpenTabs = [.. tabs.Select(tab => tab.Url).OfType<string>().Where(url => url != "about:blank")];
        settings.SelectedTab = Math.Max(0, Tabs.SelectedIndex);
        SaveSettings();
        await MiniStream.StopStreamingAsync();
        if (restartAfterClose)
        {
            ThemeService.RestartAfterExit();
        }

        // Closed again only after this Closing event has finished: a Close() inside it (when there was no stream to
        // stop, nothing above waits) is ignored by WPF, which left the window open.
        _ = Dispatcher.BeginInvoke(Close);
    }
}
