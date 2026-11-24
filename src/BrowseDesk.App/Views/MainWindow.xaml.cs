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
    private CoreWebView2Environment? environment;
    private bool closing;
    private WindowState stateBeforeFullScreen;

    public MainWindow(AppPaths paths, BrowserSettings settings, string? smokeFolder, IReadOnlyList<string> startUrls)
    {
        this.paths = paths;
        this.settings = settings;
        this.smokeFolder = smokeFolder;
        this.startUrls = startUrls;
        extensions = new ExtensionManager(paths, new HttpClient { Timeout = TimeSpan.FromMinutes(2) });

        InitializeComponent();
        Tabs.ItemsSource = tabs;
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

        Loaded += async (_, _) => await StartAsync();
    }

    public BrowserTab? Current => Tabs.SelectedItem as BrowserTab;

    internal IReadOnlyList<BrowserTab> OpenTabs => tabs;

    internal ExtensionManager Extensions => extensions;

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
        var tab = new BrowserTab();
        tab.View.Visibility = Visibility.Hidden;
        BrowserHost.Children.Add(tab.View);
        tabs.Add(tab);
        await tab.InitializeAsync(environment!);

        tab.Core.NewWindowRequested += OnNewWindowRequested;
        tab.Core.ContainsFullScreenElementChanged += (_, _) => SetFullScreen(tab.Core.ContainsFullScreenElement);
        tab.Core.HistoryChanged += (_, _) => UpdateToolbar();
        tab.PropertyChanged += OnTabChanged;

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

    private void SetFullScreen(bool fullScreen)
    {
        TabRow.Visibility = Toolbar.Visibility = fullScreen ? Visibility.Collapsed : Visibility.Visible;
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
        Close();
    }
}
