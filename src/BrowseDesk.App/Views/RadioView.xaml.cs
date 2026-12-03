using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BrowseDesk.App.Services;
using BrowseDesk.Core;
using BrowseDesk.Core.Radio;

namespace BrowseDesk.App.Views;

/// <summary>
/// The radio: search stations in Radio Browser (by name or genre), keep favourites, and play one. Where it plays is
/// chosen in the Outputs panel, like every app.
/// </summary>
public partial class RadioView : UserControl
{
    private readonly ObservableCollection<StationItem> favorites = [];
    private readonly ObservableCollection<StationItem> results = [];
    private BrowserSettings settings = new();
    private Action save = () => { };
    private RadioBrowserClient? directory;
    private RadioPlayer? player;
    private Func<RadioStation, Task> play = _ => Task.CompletedTask;
    private Func<Task> stop = () => Task.CompletedTask;
    private Func<Task<bool>> togglePause = () => Task.FromResult(false);
    private bool popularLoaded;
    private int searchNumber;

    public RadioView()
    {
        InitializeComponent();
        Favorites.ItemsSource = favorites;
        Results.ItemsSource = results;
    }

    /// <param name="stationDirectory">Null in test runs: nothing is looked up online.</param>
    public void Initialize(BrowserSettings browserSettings, Action saveSettings, RadioPlayer radioPlayer, RadioBrowserClient? stationDirectory,
        Func<RadioStation, Task> playStation, Func<Task> stopRadio, Func<Task<bool>> togglePauseRadio)
    {
        settings = browserSettings;
        save = saveSettings;
        player = radioPlayer;
        directory = stationDirectory;
        play = playStation;
        stop = stopRadio;
        togglePause = togglePauseRadio;
        player.PropertyChanged += OnPlayerChanged;

        foreach (var station in settings.RadioFavorites)
        {
            favorites.Add(new StationItem(station) { IsFavorite = true });
        }

        ShowNowPlaying();
    }

    /// <summary>The radio is shown: the first time, the most popular stations are looked up.</summary>
    public async Task ShownAsync()
    {
        if (!popularLoaded && directory is not null)
        {
            popularLoaded = true;
            await SearchAsync(string.Empty, false);
        }
    }

    /// <summary>Plays a station (also from the smoke run).</summary>
    public async Task PlayAsync(RadioStation station)
    {
        settings.LastStation = station;
        save();
        await play(station);
        ShowNowPlaying();
    }

    private void OnPlayerChanged(object? sender, PropertyChangedEventArgs e) => Dispatcher.BeginInvoke(ShowNowPlaying);

    private void ShowNowPlaying()
    {
        var station = player?.Station;
        StationTitle.Text = station?.Name ?? settings.LastStation?.Name ?? "No station";
        SongText.Text = station is null
            ? settings.LastStation is null ? "Pick a station below." : "Stopped. Click play to listen again."
            : player!.Song ?? station.Details();
        PauseGlyph.Text = player?.Station is not null && player.IsPlaying ? "" : "";
        StopButton.IsEnabled = station is not null;
        var shown = station ?? settings.LastStation;
        FavoriteNow.IsEnabled = shown is not null;
        FavoriteNowGlyph.Text = shown is not null && IsFavorite(shown) ? "" : "";

        foreach (var item in favorites.Concat(results))
        {
            item.IsCurrent = station is not null && item.Station.Url == station.Url;
        }

        NoFavorites.Visibility = favorites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool IsFavorite(RadioStation station) => favorites.Any(item => item.Station.Url == station.Url);

    private async Task SearchAsync(string text, bool byGenre)
    {
        if (directory is null)
        {
            return;
        }

        var number = ++searchNumber;
        Status.Text = "Searching…";
        try
        {
            var found = await directory.SearchAsync(text, byGenre);
            if (number != searchNumber)
            {
                return;
            }

            results.Clear();
            foreach (var station in found)
            {
                results.Add(new StationItem(station) { IsFavorite = IsFavorite(station) });
            }

            ResultsLabel.Text = string.IsNullOrWhiteSpace(text) ? "POPULAR STATIONS" : $"STATIONS FOR “{text.Trim()}”";
            Status.Text = found.Count == 0 ? "No stations found." : string.Empty;
            ShowNowPlaying();
        }
        catch (RadioBrowserException exception)
        {
            if (number == searchNumber)
            {
                Status.Text = exception.Message;
            }
        }
    }

    private async void OnSearch(object sender, RoutedEventArgs e) => await SearchAsync(SearchText.Text, SearchBy.SelectedIndex == 1);

    private async void OnSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await SearchAsync(SearchText.Text, SearchBy.SelectedIndex == 1);
        }
    }

    private async void OnPlayStation(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is StationItem item)
        {
            await PlayAsync(item.Station);
        }
    }

    private async void OnRowMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && (sender as FrameworkElement)?.DataContext is StationItem item)
        {
            e.Handled = true;
            await PlayAsync(item.Station);
        }
    }

    private void OnToggleFavorite(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is StationItem item)
        {
            ToggleFavorite(item.Station);
        }
    }

    private void OnFavoriteNow(object sender, RoutedEventArgs e)
    {
        if ((player?.Station ?? settings.LastStation) is { } station)
        {
            ToggleFavorite(station);
        }
    }

    private void ToggleFavorite(RadioStation station)
    {
        if (favorites.FirstOrDefault(item => item.Station.Url == station.Url) is { } existing)
        {
            favorites.Remove(existing);
        }
        else
        {
            favorites.Add(new StationItem(station) { IsFavorite = true });
        }

        settings.RadioFavorites = [.. favorites.Select(item => item.Station)];
        save();
        foreach (var item in results)
        {
            item.IsFavorite = IsFavorite(item.Station);
        }

        ShowNowPlaying();
    }

    private async void OnPause(object sender, RoutedEventArgs e)
    {
        if (player?.Station is null)
        {
            if (settings.LastStation is { } last)
            {
                await PlayAsync(last);
            }

            return;
        }

        try
        {
            await togglePause();
        }
        catch (InvalidOperationException exception)
        {
            Status.Text = exception.Message;
        }
    }

    private async void OnStop(object sender, RoutedEventArgs e)
    {
        await stop();
        ShowNowPlaying();
    }
}

internal static class RadioStationText
{
    public static string Details(this RadioStation station) => new StationItem(station).Details;
}
