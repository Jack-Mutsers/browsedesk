using System.Diagnostics;
using System.IO;
using System.Reflection;
using BrowseDesk.Core.Updates;

namespace BrowseDesk.App.Services;

/// <summary>
/// BrowseDesk's automatic updates. An installed copy (set up by BrowseDesk's installer) looks for a newer release on
/// GitHub at the start and every six hours, downloads and checks its installer, and installs it silently when
/// BrowseDesk closes; "Restart now" installs it at once and opens BrowseDesk again. A copy run from a build folder
/// (a developer build) never updates itself: there is no installation to update.
/// </summary>
public sealed class Updater(UpdateClient client, AppPaths paths)
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    private readonly SemaphoreSlim gate = new(1, 1);
    private System.Windows.Threading.DispatcherTimer? timer;

    public static Version Current { get; } = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);

    /// <summary>Set up by the installer: its uninstaller sits beside the exe.</summary>
    public static bool IsInstalled => File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    /// <summary>A downloaded, checked installer of a newer version, waiting to be installed.</summary>
    public (UpdateRelease Release, string Setup)? Ready { get; private set; }

    public event Action? ReadyChanged;

    public string Folder => Path.Combine(paths.Root, "Updates");

    /// <summary>Checks now, then every six hours.</summary>
    public void Start(Func<bool> enabled)
    {
        timer = new System.Windows.Threading.DispatcherTimer { Interval = Interval };
        timer.Tick += async (_, _) =>
        {
            if (enabled())
            {
                await CheckAsync();
            }
        };
        timer.Start();
        if (enabled())
        {
            _ = CheckAsync();
        }
    }

    /// <summary>Looks for a newer version and downloads it; returns what was found, for "Check for updates".</summary>
    public async Task<string> CheckAsync()
    {
        if (!IsInstalled)
        {
            return $"This is a developer build ({Current.ToString(3)}): only an installed BrowseDesk updates itself.";
        }

        await gate.WaitAsync();
        try
        {
            var latest = await client.LatestAsync();
            if (latest is null || !UpdateClient.IsNewer(Current, latest.Version))
            {
                return $"BrowseDesk {Current.ToString(3)} is the latest version.";
            }

            if (Ready?.Release.Version != latest.Version)
            {
                var setup = await client.DownloadAsync(latest, Folder);
                RemoveOldInstallers(setup);
                Ready = (latest, setup);
                ReadyChanged?.Invoke();
            }

            return $"BrowseDesk {latest.Version.ToString(3)} is ready: it installs when you close BrowseDesk.";
        }
        catch (Exception exception) when (exception is UpdateException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            paths.Write("Update check: " + exception.Message);
            return exception is UpdateException ? exception.Message : "The update could not be saved: " + exception.Message;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Starts the waiting installer silently (per-user, no admin rights). It waits until BrowseDesk has closed
    /// (/CLOSEAPPLICATIONS), keeps the choices of the first install and, with <paramref name="openAgain"/>, starts
    /// BrowseDesk again afterwards. Returns false when nothing is waiting.
    /// </summary>
    public bool InstallOnExit(bool openAgain)
    {
        if (Ready is not { } ready || !File.Exists(ready.Setup))
        {
            return false;
        }

        try
        {
            var info = new ProcessStartInfo(ready.Setup) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Folder };
            foreach (var argument in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/CLOSEAPPLICATIONS", "/CURRENTUSER",
                $"/LOG={Path.Combine(Folder, "setup.log")}", openAgain ? "/RELAUNCH=1" : "/RELAUNCH=0" })
            {
                info.ArgumentList.Add(argument);
            }

            using var _ = Process.Start(info);
            Ready = null;
            return true;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            paths.Write("Starting the update: " + exception.Message);
            return false;
        }
    }

    private void RemoveOldInstallers(string keep)
    {
        foreach (var file in Directory.GetFiles(Folder, "BrowseDesk-*-setup.exe").Where(file => !string.Equals(file, keep, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }
    }
}
