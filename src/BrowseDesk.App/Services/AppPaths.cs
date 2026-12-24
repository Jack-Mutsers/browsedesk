using System.IO;

namespace BrowseDesk.App.Services;

/// <summary>Where BrowseDesk keeps its data: the browser profile, unpacked extensions, settings and a log.</summary>
public sealed class AppPaths(string root)
{
    public static AppPaths Default() =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BrowseDesk"));

    public string Root { get; } = root;

    /// <summary>WebView2's user data: cookies, history, logins and the installed extensions' state.</summary>
    public string Profile => Path.Combine(Root, "Profile");

    /// <summary>Unpacked extension files, one folder per extension (WebView2 loads them from here).</summary>
    public string Extensions => Path.Combine(Root, "Extensions");

    public string Settings => Path.Combine(Root, "settings.json");

    public string History => Path.Combine(Root, "history.json");

    /// <summary>The audio engine's speakers and the stations they play by themselves.</summary>
    public string Audio => Path.Combine(Root, "Audio");

    public string Log => Path.Combine(Root, "browsedesk.log");

    public void Write(string message)
    {
        try
        {
            Directory.CreateDirectory(Root);
            File.AppendAllText(Log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
    }
}
