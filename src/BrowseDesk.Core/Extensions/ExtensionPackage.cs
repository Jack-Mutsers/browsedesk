using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BrowseDesk.Core.Extensions;

/// <summary>What BrowseDesk needs from an extension's manifest: its name and the pages it can open.</summary>
public sealed record ExtensionManifest(string Name, string Version, string? PopupPage, string? OptionsPage);

/// <summary>
/// Chromium extensions as files: Chrome Web Store packages (CRX) are a zip with a signed header in front; WebView2
/// loads an extension from an unpacked folder.
/// </summary>
public static partial class ExtensionPackage
{
    /// <summary>The zip inside a CRX (versions 2 and 3); a plain zip is returned as is.</summary>
    public static byte[] ZipFromCrx(byte[] package)
    {
        if (package.Length >= 4 && package[0] == 'P' && package[1] == 'K')
        {
            return package;
        }

        if (package.Length < 16 || package[0] != 'C' || package[1] != 'r' || package[2] != '2' || package[3] != '4')
        {
            throw new InvalidDataException("This is not a Chrome extension package (CRX) or zip.");
        }

        var version = BinaryPrimitives.ReadUInt32LittleEndian(package.AsSpan(4));
        var start = version switch
        {
            3 => 12 + (int)BinaryPrimitives.ReadUInt32LittleEndian(package.AsSpan(8)),
            2 => 16 + (int)BinaryPrimitives.ReadUInt32LittleEndian(package.AsSpan(8)) + (int)BinaryPrimitives.ReadUInt32LittleEndian(package.AsSpan(12)),
            _ => throw new InvalidDataException($"Unsupported CRX version {version}."),
        };

        if (start <= 0 || start >= package.Length)
        {
            throw new InvalidDataException("The extension package is damaged.");
        }

        return package[start..];
    }

    /// <summary>Unpacks a zip (or CRX) into <paramref name="folder"/>, which is emptied first.</summary>
    public static void Unpack(byte[] package, string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        Directory.CreateDirectory(folder);
        using var zip = new ZipArchive(new MemoryStream(ZipFromCrx(package)), ZipArchiveMode.Read);
        var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;

        foreach (var entry in zip.Entries)
        {
            var target = Path.GetFullPath(Path.Combine(folder, entry.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"The package contains an unsafe path: {entry.FullName}");
            }

            if (entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }

        // Some zips put everything in one top folder; WebView2 needs the manifest at the root.
        if (!File.Exists(Path.Combine(folder, "manifest.json")) && Directory.GetDirectories(folder) is [var only] && File.Exists(Path.Combine(only, "manifest.json")))
        {
            foreach (var item in Directory.EnumerateFileSystemEntries(only))
            {
                var destination = Path.Combine(folder, Path.GetFileName(item));
                if (Directory.Exists(item))
                {
                    Directory.Move(item, destination);
                }
                else
                {
                    File.Move(item, destination);
                }
            }

            Directory.Delete(only);
        }
    }

    public static ExtensionManifest ReadManifest(string folder)
    {
        var path = Path.Combine(folder, "manifest.json");
        if (!File.Exists(path))
        {
            throw new InvalidDataException("The extension has no manifest.json.");
        }

        using var json = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = json.RootElement;

        static string? Text(JsonElement element, params string[] path)
        {
            foreach (var key in path)
            {
                if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(key, out element))
                {
                    return null;
                }
            }

            return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        }

        return new ExtensionManifest(
            Text(root, "name") ?? "Extension",
            Text(root, "version") ?? "0",
            Text(root, "action", "default_popup") ?? Text(root, "browser_action", "default_popup"),
            Text(root, "options_ui", "page") ?? Text(root, "options_page"));
    }

    /// <summary>The 32-letter extension id from a Chrome Web Store link or the id itself; null when there is none.</summary>
    public static string? ChromeWebStoreId(string input)
    {
        var match = WebStoreId().Match(input.Trim());
        return match.Success ? match.Value : null;
    }

    /// <summary>Google's download address for a Chrome Web Store extension (the CRX the store itself installs).</summary>
    public static string ChromeWebStoreDownloadUrl(string id, string browserVersion) =>
        $"https://clients2.google.com/service/update2/crx?response=redirect&prodversion={browserVersion}&acceptformat=crx2,crx3&x=id%3D{id}%26uc";

    /// <summary>The Chromium zip of a uBlock Origin Lite release (GitHub API release JSON); null when missing.</summary>
    public static (string Version, string Url)? UBlockLiteAsset(string releaseJson)
    {
        using var json = JsonDocument.Parse(releaseJson);
        var version = json.RootElement.TryGetProperty("tag_name", out var tag) ? tag.GetString() ?? "" : "";

        foreach (var asset in json.RootElement.TryGetProperty("assets", out var assets) ? assets.EnumerateArray() : default)
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (name.Contains("chromium", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return (version, asset.GetProperty("browser_download_url").GetString()!);
            }
        }

        return null;
    }

    [GeneratedRegex("(?<![a-p])[a-p]{32}(?![a-p])")]
    private static partial Regex WebStoreId();
}
