using System.Diagnostics;
using System.Windows;
using BrowseDesk.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace BrowseDesk.App.Services;

/// <summary>
/// Applies the WPF Fluent theme (light, dark, or what Windows uses) with BrowseDesk's own colours, once at start-up
/// and before the styles load (they are BasedOn Fluent defaults, looked up when they load). Same as GitDesk.
/// </summary>
public static class ThemeService
{
    public static bool IsDark { get; private set; }

    public static bool SystemUsesDarkTheme()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
    }

    /// <summary>Whether <paramref name="value"/> would look different from the theme BrowseDesk runs with now.</summary>
    public static bool Differs(ThemePreference value) =>
        IsDark != (value == ThemePreference.Dark || value == ThemePreference.System && SystemUsesDarkTheme());

    /// <summary>What web pages are told through prefers-color-scheme: "System" lets them follow Windows.</summary>
    public static CoreWebView2PreferredColorScheme ColorSchemeFor(ThemePreference value) => value switch
    {
        ThemePreference.Light => CoreWebView2PreferredColorScheme.Light,
        ThemePreference.Dark => CoreWebView2PreferredColorScheme.Dark,
        _ => CoreWebView2PreferredColorScheme.Auto,
    };

    /// <summary>Starts BrowseDesk again once this instance has exited (a hidden cmd waits a moment, then starts it).</summary>
    public static void RestartAfterExit()
    {
        if (Environment.ProcessPath is not { } exe)
        {
            return;
        }

        Process.Start(new ProcessStartInfo("cmd.exe", $"/c timeout /t 2 /nobreak >nul & start \"\" \"{exe}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
    }

    public static void ApplyAtStartup(ThemePreference value)
    {
        var app = Application.Current;
        IsDark = value == ThemePreference.Dark || value == ThemePreference.System && SystemUsesDarkTheme();
        app.ThemeMode = IsDark ? ThemeMode.Dark : ThemeMode.Light;

        // Found by name: setting ThemeMode adds WPF's Fluent dictionary to the list, so the position can't be trusted.
        var dictionaries = app.Resources.MergedDictionaries;
        var colors = new ResourceDictionary { Source = new Uri(IsDark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative) };
        var existing = dictionaries.FirstOrDefault(d => d.Source?.OriginalString is "Themes/Light.xaml" or "Themes/Dark.xaml");
        if (existing is not null)
        {
            dictionaries[dictionaries.IndexOf(existing)] = colors;
        }
        else
        {
            dictionaries.Insert(0, colors);
        }

        dictionaries.Add(new ResourceDictionary { Source = new Uri("Themes/Styles.xaml", UriKind.Relative) });
    }
}
