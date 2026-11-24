using System.IO;
using System.Windows;
using System.Windows.Threading;
using BrowseDesk.App.Services;
using BrowseDesk.App.Views;
using BrowseDesk.Core;

namespace BrowseDesk.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // --ui-smoke <folder>: the hidden test run (build\ui-smoke.ps1) with a throw-away profile in that folder.
        var smokeFolder = e.Args is ["--ui-smoke", var folder, ..] ? Path.GetFullPath(folder) : null;
        var paths = smokeFolder is null ? AppPaths.Default() : new AppPaths(Path.Combine(smokeFolder, "data"));
        var settings = BrowserSettings.Load(paths.Settings);

        DispatcherUnhandledException += (_, args) =>
        {
            paths.Write("Unhandled: " + args.Exception);
            if (smokeFolder is not null)
            {
                File.WriteAllText(Path.Combine(smokeFolder, "result.json"), $$"""{"ok":false,"error":{{System.Text.Json.JsonSerializer.Serialize(args.Exception.Message)}}}""");
                Shutdown(1);
            }
            else
            {
                MessageBox.Show(args.Exception.Message, "BrowseDesk", MessageBoxButton.OK, MessageBoxImage.Error);
            }

            args.Handled = true;
        };

        ThemeService.ApplyAtStartup(settings.Theme);
        ScrollWheel.Register();
        WordSelection.Register();

        var urls = e.Args.Where(arg => !arg.StartsWith("--", StringComparison.Ordinal) && arg != smokeFolder).ToList();
        var window = new MainWindow(paths, settings, smokeFolder, urls);
        MainWindow = window;
        window.Show();
    }
}
