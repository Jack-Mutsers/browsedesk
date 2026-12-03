using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using BrowseDesk.Core.Radio;
using Microsoft.Web.WebView2.Core;

namespace BrowseDesk.App.Services;

/// <summary>
/// Plays the radio in a browser tab nobody sees: a small player page from <see cref="RadioProxy"/>, so the station can
/// be captured for the speakers and Bluetooth like any tab, and its song on air is known.
/// </summary>
public sealed class RadioPlayer : INotifyPropertyChanged, IDisposable
{
    private readonly RadioProxy proxy = new();
    private RadioStation? station;
    private string? stationId;
    private string? song;
    private bool isPlaying;

    public RadioPlayer()
    {
        proxy.TitleChanged += (id, title) => Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (id == stationId && Tab is { } tab)
            {
                Song = title;
                _ = tab.Core.ExecuteScriptAsync($"window.__radioSong?.({JsonSerializer.Serialize(title)})");
            }
        });
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The player's tab; null until the first station plays.</summary>
    public BrowserTab? Tab { get; private set; }

    /// <summary>The station playing (or paused); null when stopped.</summary>
    public RadioStation? Station { get => station; private set => Set(ref station, value); }

    /// <summary>The song on air, when the station says.</summary>
    public string? Song { get => song; private set => Set(ref song, value); }

    public bool IsPlaying { get => isPlaying; private set => Set(ref isPlaying, value); }

    public string NowPlaying => Station is null ? "No station" : Song is null ? Station.Name : $"{Song} · {Station.Name}";

    /// <param name="host">Where the (hidden) player lives in the window.</param>
    /// <param name="muted">Smoke runs: never a sound on this PC.</param>
    public async Task PlayAsync(RadioStation next, CoreWebView2Environment environment, Panel host, bool muted)
    {
        if (Tab is null)
        {
            // Visible to Chromium, but without a pixel on screen: a page that has never been visible doesn't load its media.
            var tab = new BrowserTab();
            tab.View.Width = 0;
            tab.View.Height = 0;
            tab.View.HorizontalAlignment = HorizontalAlignment.Left;
            tab.View.VerticalAlignment = VerticalAlignment.Bottom;
            host.Children.Add(tab.View);
            await tab.InitializeAsync(environment);
            tab.Core.IsMuted = muted;
            tab.Core.IsDocumentPlayingAudioChanged += (_, _) => IsPlaying = tab.Core.IsDocumentPlayingAudio;
            Tab = tab;
        }

        Station = next;
        Song = null;

        // Played (and sent to the speakers) from an address that keeps working; the station itself stays as saved.
        Tab.Navigate(proxy.Register(next with { Url = StationUrl.Stable(next.Url) }, out var id));
        stationId = id;
    }

    public void Stop()
    {
        Station = null;
        Song = null;
        stationId = null;
        Tab?.Navigate("about:blank");
    }

    public void Dispose()
    {
        proxy.Dispose();
        Tab?.View.Dispose();
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, value))
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
            if (name is nameof(Station) or nameof(Song))
            {
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NowPlaying)));
            }
        }
    }
}
