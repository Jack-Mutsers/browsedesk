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
