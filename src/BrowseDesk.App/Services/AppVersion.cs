using System.Reflection;

namespace BrowseDesk.App.Services;

/// <summary>The running version, shown in the title bar so it's clear which build is open (installed release or local dev build).</summary>
public static class AppVersion
{
    public static string Display { get; } = Read();

    /// <summary>"BrowseDesk v0.1.1", or "BrowseDesk v0.1.0 (Debug)" for a developer build.</summary>
    public static string AppName { get; } = "BrowseDesk " + Display;

    private static string Read()
    {
        var assembly = typeof(AppVersion).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3) ?? "?";
        // The SDK appends "+<commit sha>" to the informational version; the number alone is enough here.
        var plus = version.IndexOf('+');
        if (plus >= 0)
        {
            version = version[..plus];
        }
#if DEBUG
        version += " (Debug)";
#endif
        return "v" + version;
    }
}
