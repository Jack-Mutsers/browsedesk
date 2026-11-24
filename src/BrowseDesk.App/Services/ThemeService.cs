using System.Windows;
using BrowseDesk.Core;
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

    public static void ApplyAtStartup(ThemePreference value)
    {
        var app = Application.Current;
        IsDark = value == ThemePreference.Dark || value == ThemePreference.System && SystemUsesDarkTheme();
        app.ThemeMode = IsDark ? ThemeMode.Dark : ThemeMode.Light;

        var dictionaries = app.Resources.MergedDictionaries;
        dictionaries[0] = new ResourceDictionary { Source = new Uri(IsDark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative) };
        dictionaries.Add(new ResourceDictionary { Source = new Uri("Themes/Styles.xaml", UriKind.Relative) });
    }
}
