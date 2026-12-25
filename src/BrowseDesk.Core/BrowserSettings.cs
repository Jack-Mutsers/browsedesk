using System.Text.Json;

namespace BrowseDesk.Core;

/// <summary>A page on the favorites bar.</summary>
public sealed record Favorite(string Title, string Url);

public enum ThemePreference
{
    System,
    Light,
    Dark,
}

/// <summary>BrowseDesk's settings and the tabs to reopen, kept as JSON in the app's data folder.</summary>
public sealed class BrowserSettings
{
    public string SearchTemplate { get; set; } = AddressInput.DefaultSearch;

    public string HomePage { get; set; } = "https://duckduckgo.com/";

    public ThemePreference Theme { get; set; } = ThemePreference.System;

    /// <summary>The tabs open at the last close, reopened at the next start.</summary>
    public List<string> OpenTabs { get; set; } = [];

    public int SelectedTab { get; set; }

    /// <summary>Each open tab's outputs, in the order of <see cref="OpenTabs"/> (null: the web browser's last used).</summary>
    public List<BrowseDesk.Core.Outputs.AppOutputs?> OpenTabOutputs { get; set; } = [];

    public bool MiniStreamPanelOpen { get; set; } = true;

    /// <summary>Stream "only on the speakers": the tab is muted on this PC while it streams.</summary>
    public bool OnlyOnSpeakers { get; set; } = true;

    /// <summary>The speakers ticked in the MiniStream panel.</summary>
    public List<string> SelectedSpeakers { get; set; } = [];

    /// <summary>The favorites bar, in its order.</summary>
    public List<Favorite> Favorites { get; set; } = [];

    public bool FavoritesBarVisible { get; set; } = true;

    /// <summary>Open YouTube links without start_radio and the automatic Mix playlist (see <see cref="YouTubeMix"/>).</summary>
    public bool BlockYouTubeMixes { get; set; } = true;

    /// <summary>Answer YouTube's "Video paused. Continue watching?" so a stream to the speakers keeps playing.</summary>
    public bool KeepYouTubePlaying { get; set; } = true;

    /// <summary>Move on to the next video where a long music video starts playing its tracklist a second time.</summary>
    public bool SkipYouTubeRepeats { get; set; } = true;

    /// <summary>Look for new versions on GitHub and install them when BrowseDesk closes (installed copies only).</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>The app shown on the left: <see cref="BrowseDesk.Core.Outputs.AudioApps"/>.</summary>
    public string SelectedApp { get; set; } = BrowseDesk.Core.Outputs.AudioApps.Web;

    /// <summary>Each app's outputs, by app (see <see cref="OutputsFor"/>).</summary>
    public Dictionary<string, BrowseDesk.Core.Outputs.AppOutputs> Outputs { get; set; } = [];

    /// <summary>The type of output shown in the Outputs panel's dropdown (<see cref="Outputs.OutputTypes"/>).</summary>
    public string OutputsView { get; set; } = BrowseDesk.Core.Outputs.OutputTypes.Google;

    /// <summary>The speakers turned down with Dempen and the volume (0 to 1) each goes back to (see <see cref="MiniStream.VolumeDampener"/>).</summary>
    public Dictionary<string, double> VolumesBeforeDampening { get; set; } = [];

    /// <summary>The radio stations kept as favourites, in their order.</summary>
    public List<Radio.RadioStation> RadioFavorites { get; set; } = [];

    /// <summary>The station that played last, to start again with.</summary>
    public Radio.RadioStation? LastStation { get; set; }

    /// <summary>
    /// An app's outputs. The web browser's start from the settings of the time before apps (the ticked speakers and
    /// "only on the speakers"); the other apps play on this PC until speakers are chosen.
    /// </summary>
    public BrowseDesk.Core.Outputs.AppOutputs OutputsFor(string app)
    {
        if (!Outputs.TryGetValue(app, out var outputs))
        {
            outputs = app == BrowseDesk.Core.Outputs.AudioApps.Web
                ? new() { Speakers = [.. SelectedSpeakers], Local = OnlyOnSpeakers ? BrowseDesk.Core.Outputs.LocalTarget.Silent : BrowseDesk.Core.Outputs.LocalTarget.ThisPc }
                : new();
            Outputs[app] = outputs;
        }

        return outputs;
    }

    /// <summary>uBlock Origin Lite was installed (or deliberately removed: then it is not installed again).</summary>
    public bool UBlockLiteHandled { get; set; }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static BrowserSettings Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<BrowserSettings>(File.ReadAllText(path)) ?? new() : new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, Json));
        File.Move(temporary, path, overwrite: true);
    }
}
