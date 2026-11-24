using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace BrowseDesk.App.Services;

/// <summary>
/// Starts MiniDesk Audio when it isn't running. Its exe is found through the registration it writes for MiniStream
/// (the Firefox native messaging host "ministream"), so it must have run once on this PC.
/// </summary>
public static class MiniDeskAudioLauncher
{
    public static string? FindExe()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Mozilla\NativeMessagingHosts\ministream");
            if (key?.GetValue(string.Empty) is not string manifest || !File.Exists(manifest))
            {
                return null;
            }

            using var json = JsonDocument.Parse(File.ReadAllText(manifest));
            var exe = json.RootElement.GetProperty("path").GetString();

            return exe is not null && File.Exists(exe) ? exe : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or KeyNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Starts it detached (its "--launch" option); false when MiniDesk Audio isn't installed.</summary>
    public static bool Launch()
    {
        if (FindExe() is not { } exe)
        {
            return false;
        }

        using var process = Process.Start(new ProcessStartInfo(exe, "--launch") { UseShellExecute = false, CreateNoWindow = true });
        process?.WaitForExit(5000);

        return true;
    }
}
