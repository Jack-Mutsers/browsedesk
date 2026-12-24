using System.ComponentModel;
using System.Runtime.CompilerServices;
using BrowseDesk.Core.MiniStream;

namespace BrowseDesk.App.Views;

/// <summary>One speaker row in the Outputs panel.</summary>
public sealed class SpeakerItem(Speaker speaker) : INotifyPropertyChanged
{
    private bool isSelected;
    private string state = "Checking…";
    private string? artist;
    private double volume;
    private bool muted;
    private bool isReachable;
    private bool playsOurStream;
    private bool playsAnyOfOurs;
    private bool isDampened;

    public event PropertyChangedEventHandler? PropertyChanged;

    public Speaker Speaker { get; set; } = speaker;

    public string Id => Speaker.Id;

    public string Name => Speaker.Name;

    public bool IsSelected { get => isSelected; set => Set(ref isSelected, value); }

    /// <summary>What it plays: the stream's title, the app and its title, Idle or Not reachable.</summary>
    public string State { get => state; set => Set(ref state, value); }

    public string? Artist { get => artist; set { Set(ref artist, value); Changed(nameof(HasArtist)); } }

    public bool HasArtist => !string.IsNullOrEmpty(Artist);

    /// <summary>0 to 100.</summary>
    public double Volume { get => volume; set => Set(ref volume, value); }

    public bool Muted { get => muted; set { Set(ref muted, value); Changed(nameof(MuteGlyph)); } }

    public string MuteGlyph => Muted ? "" : "";

    public bool IsReachable { get => isReachable; set => Set(ref isReachable, value); }

    /// <summary>Not for a group made in Google Home: its volume moves that of its members, so Dempen works on those.</summary>
    public bool CanDampen => Speaker.Model != "Google Cast Group";

    /// <summary>Turned down with Dempen; it goes back to the volume it had.</summary>
    public bool IsDampened { get => isDampened; set => Set(ref isDampened, value); }

    /// <summary>It plays the stream of the app shown in the Outputs panel.</summary>
    public bool PlaysOurStream { get => playsOurStream; set => Set(ref playsOurStream, value); }

    /// <summary>It plays a stream of one of BrowseDesk's apps (it can be disconnected here).</summary>
    public bool PlaysAnyOfOurs { get => playsAnyOfOurs; set => Set(ref playsAnyOfOurs, value); }

    /// <summary>The app whose stream it plays.</summary>
    public BrowseDesk.App.Services.AudioSource? PlayingSource { get; set; }

    /// <summary>It plays a stream of the audio engine that no source here controls any more (released, then a new station).</summary>
    public bool PlaysReleasedStream { get; set; }

    /// <summary>The volume slider is being dragged: refreshes leave it alone.</summary>
    public bool IsDraggingVolume { get; set; }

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
