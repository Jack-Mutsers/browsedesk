using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using BrowseDesk.App.Services;

namespace BrowseDesk.App.Views;

/// <summary>Spotify: what it plays now and play/pause/next/previous. Where it plays is chosen in the Outputs panel.</summary>
public partial class SpotifyView : UserControl
{
    private SpotifyMedia? media;

    public SpotifyView()
    {
        InitializeComponent();
    }

    public void Initialize(SpotifyMedia spotifyMedia)
    {
        media = spotifyMedia;
        media.PropertyChanged += OnMediaChanged;
        Show();
    }

    private void OnMediaChanged(object? sender, PropertyChangedEventArgs e) => Dispatcher.BeginInvoke(Show);

    private void Show()
    {
        if (media is null)
        {
            return;
        }

        TrackTitle.Text = media.IsRunning ? media.Title ?? "Spotify" : "Spotify is not open";
        TrackArtist.Text = media.IsRunning ? media.Artist ?? string.Empty : "Open Spotify and play something; BrowseDesk shows it here.";
        TrackAlbum.Text = media.IsRunning ? media.Album ?? string.Empty : string.Empty;
        Cover.Source = media.Cover;
        PlayPauseGlyph.Text = media.IsPlaying ? "" : "";
        Controls.Visibility = media.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        OpenSpotify.Visibility = media.IsRunning ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnPlayPause(object sender, RoutedEventArgs e) => await (media?.TogglePlayPauseAsync() ?? Task.CompletedTask);

    private async void OnNext(object sender, RoutedEventArgs e) => await (media?.NextAsync() ?? Task.CompletedTask);

    private async void OnPrevious(object sender, RoutedEventArgs e) => await (media?.PreviousAsync() ?? Task.CompletedTask);

    private void OnOpenSpotify(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("spotify:") { UseShellExecute = true });
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            TrackArtist.Text = "Spotify is not installed on this PC.";
        }
    }
}
