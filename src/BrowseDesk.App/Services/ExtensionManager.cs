using System.IO;
using System.Net.Http;
using System.Text.Json;
using BrowseDesk.Core;
using BrowseDesk.Core.Extensions;
using Microsoft.Web.WebView2.Core;

namespace BrowseDesk.App.Services;

/// <summary>An installed extension with the pages BrowseDesk can open for it (WebView2 has no extension toolbar).</summary>
public sealed record InstalledExtension(CoreWebView2BrowserExtension Extension, ExtensionManifest? Manifest)
{
    public string Name => Extension.Name;

    public string? PopupUrl => Manifest?.PopupPage is { } page ? $"chrome-extension://{Extension.Id}/{page.TrimStart('/')}" : null;

    public string? OptionsUrl => Manifest?.OptionsPage is { } page ? $"chrome-extension://{Extension.Id}/{page.TrimStart('/')}" : null;
}

/// <summary>
/// Extensions in BrowseDesk's WebView2 profile, unpacked under <see cref="AppPaths.Extensions"/>. uBlock Origin Lite
/// (the Chromium version of uBlock Origin; classic uBlock Origin no longer runs in Chromium) is installed from its
/// official GitHub release at the first start. Others come from the Chrome Web Store or a folder, zip or CRX.
/// </summary>
public sealed class ExtensionManager(AppPaths paths, HttpClient http)
{
    private const string UBlockLiteRelease = "https://api.github.com/repos/uBlockOrigin/uBOL-home/releases/latest";

    private string IndexPath => Path.Combine(paths.Extensions, "index.json");

    /// <summary>The extensions installed through BrowseDesk (WebView2's own built-in ones, like the PDF viewer, are left out).</summary>
    public async Task<IReadOnlyList<InstalledExtension>> ListAsync(CoreWebView2Profile profile)
    {
        var index = LoadIndex();
        var extensions = await profile.GetBrowserExtensionsAsync();

        return [.. extensions
            .Where(extension => index.ContainsKey(extension.Id))
            .Select(extension => new InstalledExtension(extension, TryReadManifest(index[extension.Id])))
            .OrderBy(extension => extension.Name, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Installs uBlock Origin Lite once; removing it later is respected (it is not installed again).</summary>
    public async Task EnsureUBlockLiteAsync(CoreWebView2Profile profile, BrowserSettings settings)
    {
        if (settings.UBlockLiteHandled)
        {
            return;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, UBlockLiteRelease);
        request.Headers.UserAgent.ParseAdd("BrowseDesk");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();

        var asset = ExtensionPackage.UBlockLiteAsset(await response.Content.ReadAsStringAsync())
            ?? throw new InvalidOperationException("The uBlock Origin Lite release has no Chromium package.");

        await InstallAsync(profile, await http.GetByteArrayAsync(asset.Url), "ublock-origin-lite");
        settings.UBlockLiteHandled = true;
        paths.Write($"Installed uBlock Origin Lite {asset.Version}.");
    }

    public async Task<InstalledExtension> AddFromWebStoreAsync(CoreWebView2Profile profile, string linkOrId, string browserVersion)
    {
        var id = ExtensionPackage.ChromeWebStoreId(linkOrId)
            ?? throw new InvalidOperationException("That is not a Chrome Web Store link or extension id.");
        var version = browserVersion.Split(' ')[0];

        return await InstallAsync(profile, await http.GetByteArrayAsync(ExtensionPackage.ChromeWebStoreDownloadUrl(id, version)), id);
    }

    /// <summary>From an unpacked extension folder, or a .zip or .crx file. The files are copied into BrowseDesk.</summary>
    public async Task<InstalledExtension> AddFromPathAsync(CoreWebView2Profile profile, string path)
    {
        if (!Directory.Exists(path))
        {
            return await InstallAsync(profile, await File.ReadAllBytesAsync(path), Path.GetFileNameWithoutExtension(path));
        }

        var folder = NewFolder(Path.GetFileName(path.TrimEnd('\\', '/')));
        CopyDirectory(path, folder);

        return await LoadAsync(profile, folder);
    }

    public async Task RemoveAsync(InstalledExtension installed)
    {
        await installed.Extension.RemoveAsync();
        var index = LoadIndex();
        if (index.Remove(installed.Extension.Id, out var folder))
        {
            SaveIndex(index);
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (IOException exception)
            {
                paths.Write($"Removing {folder}: {exception.Message}");
            }
        }
    }

    private async Task<InstalledExtension> InstallAsync(CoreWebView2Profile profile, byte[] package, string name)
    {
        var folder = NewFolder(name);
        ExtensionPackage.Unpack(package, folder);

        return await LoadAsync(profile, folder);
    }

    private async Task<InstalledExtension> LoadAsync(CoreWebView2Profile profile, string folder)
    {
        var manifest = ExtensionPackage.ReadManifest(folder);
        var extension = await profile.AddBrowserExtensionAsync(folder);
        var index = LoadIndex();
        index[extension.Id] = folder;
        SaveIndex(index);

        return new InstalledExtension(extension, manifest);
    }

    private string NewFolder(string name)
    {
        var safe = string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-')).Trim('-');
        return Path.Combine(paths.Extensions, $"{(safe.Length == 0 ? "extension" : safe)}-{DateTime.Now:yyyyMMddHHmmss}");
    }

    private static ExtensionManifest? TryReadManifest(string folder)
    {
        try
        {
            return ExtensionPackage.ReadManifest(folder);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
        {
            return null;
        }
    }

    private Dictionary<string, string> LoadIndex()
    {
        try
        {
            return File.Exists(IndexPath) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(IndexPath)) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void SaveIndex(Dictionary<string, string> index)
    {
        Directory.CreateDirectory(paths.Extensions);
        File.WriteAllText(IndexPath, JsonSerializer.Serialize(index, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
        }
    }
}
