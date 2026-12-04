using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using Windows.Media.Control;

namespace BrowseDesk.App.Services;

/// <summary>
/// What Spotify plays and its play/pause/next/previous, through Windows' media sessions (the same as the volume flyout
/// of Windows shows). Read every two seconds; nothing is sent to Spotify unless a button is clicked.
/// </summary>
public sealed class SpotifyMedia : INotifyPropertyChanged
{
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private GlobalSystemMediaTransportControlsSession? session;
    private bool isRunning;
    private bool isPlaying;
    private string? title;
    private string? artist;
    private string? album;
    private BitmapImage? cover;
    private string? coverOf;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Spotify is open (it has a media session).</summary>
    public bool IsRunning { get => isRunning; private set => Set(ref isRunning, value); }

    public bool IsPlaying { get => isPlaying; private set => Set(ref isPlaying, value); }

    public string? Title { get => title; private set => Set(ref title, value); }

    public string? Artist { get => artist; private set => Set(ref artist, value); }

    public string? Album { get => album; private set => Set(ref album, value); }

    public BitmapImage? Cover { get => cover; private set => Set(ref cover, value); }

    public async Task RefreshAsync()
    {
        try
        {
            manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            session = manager.GetSessions().FirstOrDefault(candidate => candidate.SourceAppUserModelId.Contains("Spotify", StringComparison.OrdinalIgnoreCase));
            if (session is null)
            {
                IsRunning = IsPlaying = false;
                Title = Artist = Album = null;
                Cover = null;
                coverOf = null;
                return;
            }

            IsRunning = true;
            IsPlaying = session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var properties = await session.TryGetMediaPropertiesAsync();
            Title = string.IsNullOrWhiteSpace(properties.Title) ? null : properties.Title;
            Artist = string.IsNullOrWhiteSpace(properties.Artist) ? null : properties.Artist;
            Album = string.IsNullOrWhiteSpace(properties.AlbumTitle) ? null : properties.AlbumTitle;

            var key = $"{Title}|{Artist}|{Album}";
            if (key != coverOf)
            {
                coverOf = key;
                Cover = properties.Thumbnail is null ? null : await ReadCoverAsync(properties.Thumbnail);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            // Windows' media sessions are not available (or Spotify closed while reading): try again next time.
            session = null;
        }
    }

    public Task TogglePlayPauseAsync() => SendAsync(current => current.TryTogglePlayPauseAsync());

    public Task NextAsync() => SendAsync(current => current.TrySkipNextAsync());

    public Task PreviousAsync() => SendAsync(current => current.TrySkipPreviousAsync());

    private async Task SendAsync(Func<GlobalSystemMediaTransportControlsSession, global::Windows.Foundation.IAsyncOperation<bool>> command)
    {
        if (session is { } current)
        {
            try
            {
                await command(current);
            }
            catch (System.Runtime.InteropServices.COMException)
            {
            }

            await Task.Delay(300);
            await RefreshAsync();
        }
    }

    private static async Task<BitmapImage?> ReadCoverAsync(global::Windows.Storage.Streams.IRandomAccessStreamReference thumbnail)
    {
        try
        {
            using var source = await thumbnail.OpenReadAsync();
            using var stream = source.AsStreamForRead();
            var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            memory.Position = 0;

            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = memory;
            image.EndInit();
            image.Freeze();

            return image;
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, value))
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
