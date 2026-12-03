using System.ComponentModel;
using System.Runtime.CompilerServices;
using BrowseDesk.Core.Radio;

namespace BrowseDesk.App.Views;

/// <summary>One station row in the radio's favourites or search results.</summary>
public sealed class StationItem(RadioStation station) : INotifyPropertyChanged
{
    private bool isFavorite;
    private bool isCurrent;

    public event PropertyChangedEventHandler? PropertyChanged;

    public RadioStation Station { get; } = station;

    public string Name => Station.Name;

    /// <summary>Genres, country and format: "jazz, lounge · NL · MP3 128 kbps".</summary>
    public string Details => string.Join(" · ", new[]
    {
        Station.Tags,
        Station.Country,
        $"{Station.Codec} {(Station.Bitrate > 0 ? $"{Station.Bitrate} kbps" : string.Empty)}".Trim(),
    }.Where(part => !string.IsNullOrWhiteSpace(part)));

    public bool IsFavorite
    {
        get => isFavorite;
        set
        {
            Set(ref isFavorite, value);
            Changed(nameof(FavoriteGlyph));
            Changed(nameof(FavoriteHint));
        }
    }

    public string FavoriteGlyph => IsFavorite ? "" : "";

    public string FavoriteHint => IsFavorite ? "Remove from favourites" : "Keep in favourites";

    /// <summary>It is the station playing.</summary>
    public bool IsCurrent { get => isCurrent; set => Set(ref isCurrent, value); }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, value))
        {
            field = value;
            Changed(name);
        }
    }

    private void Changed(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
