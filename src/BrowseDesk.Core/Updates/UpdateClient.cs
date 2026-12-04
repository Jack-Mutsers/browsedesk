using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace BrowseDesk.Core.Updates;

/// <summary>A newer BrowseDesk on GitHub: its version and the installer to download.</summary>
public sealed record UpdateRelease(Version Version, string Tag, string SetupName, string SetupUrl, long Size, string? Sha256, string PageUrl);

public class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Finds and downloads BrowseDesk's updates: the latest release of the public repository on GitHub and its per-user
/// installer (<c>BrowseDesk-&lt;version&gt;-win-x64-setup.exe</c>, built by build.ps1). No sign-in is needed. The download
/// is checked against the SHA-256 GitHub records for the file, so a damaged or swapped file is never run.
/// </summary>
public sealed class UpdateClient(HttpClient http, string repository = UpdateClient.Repository)
{
    public const string Repository = "Jack-Mutsers/browsedesk";

    public static UpdateClient Create()
    {
        var http = new HttpClient { BaseAddress = new Uri("https://api.github.com/"), Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("BrowseDesk-Updater");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");

        return new UpdateClient(http);
    }

    /// <summary>The latest published release, or null when there is none (yet) or it has no installer.</summary>
    public async Task<UpdateRelease?> LatestAsync(CancellationToken cancellationToken = default)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync($"repos/{repository}/releases/latest", cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            throw new UpdateException("GitHub could not be reached to check for updates.", exception);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new UpdateException($"GitHub answered the update check with an error ({(int)response.StatusCode}).");
            }

            var release = await response.Content.ReadFromJsonAsync<ReleaseDto>(cancellationToken);
            return release is null ? null : ToUpdate(release);
        }
    }

    internal static UpdateRelease? ToUpdate(ReleaseDto release)
    {
        if (release.Draft || release.Prerelease || ParseVersion(release.TagName) is not { } version)
        {
            return null;
        }

        var setup = (release.Assets ?? []).FirstOrDefault(asset =>
            asset.Name is { } name && name.StartsWith("BrowseDesk-", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith("-win-x64-setup.exe", StringComparison.OrdinalIgnoreCase) && asset.DownloadUrl is not null);
        if (setup is null)
        {
            return null;
        }

        var sha256 = setup.Digest is { } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? digest["sha256:".Length..].ToLowerInvariant() : null;
        return new UpdateRelease(version, release.TagName!, setup.Name!, setup.DownloadUrl!, setup.Size, sha256, release.HtmlUrl ?? string.Empty);
    }

    /// <summary>v0.1.4 or 0.1.4 (major.minor.patch); anything else (a pre-release label) is not an update.</summary>
    public static Version? ParseVersion(string? tag)
    {
        var text = tag?.Trim().TrimStart('v', 'V');
        return Version.TryParse(text, out var version) && version.Build >= 0 && version.Revision < 0 ? version : null;
    }

    /// <summary>Whether <paramref name="latest"/> is newer than the running version (its 4th part is ignored).</summary>
    public static bool IsNewer(Version current, Version latest) =>
        new Version(latest.Major, latest.Minor, Math.Max(0, latest.Build)) > new Version(current.Major, current.Minor, Math.Max(0, current.Build));

    /// <summary>
    /// Downloads the installer into <paramref name="folder"/> (kept there: a second call returns the file at once) and
    /// checks it. Returns its path.
    /// </summary>
    public async Task<string> DownloadAsync(UpdateRelease release, string folder, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, Path.GetFileName(release.SetupName));
        if (File.Exists(target) && Matches(target, release))
        {
            return target;
        }

        var partial = target + ".partial";
        try
        {
            using (var response = await http.GetAsync(release.SetupUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                if (!response.IsSuccessStatusCode)
                {
                    throw new UpdateException($"The update could not be downloaded ({(int)response.StatusCode}).");
                }

                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None);
                await source.CopyToAsync(file, cancellationToken);
            }

            if (!Matches(partial, release))
            {
                throw new UpdateException("The downloaded update is not the file GitHub lists (its checksum differs); it was thrown away.");
            }

            File.Move(partial, target, overwrite: true);
            return target;
        }
        catch (HttpRequestException exception)
        {
            throw new UpdateException("The update could not be downloaded.", exception);
        }
        finally
        {
            if (File.Exists(partial))
            {
                File.Delete(partial);
            }
        }
    }

    /// <summary>The file has the size GitHub lists and, when GitHub lists one, the same SHA-256.</summary>
    public static bool Matches(string file, UpdateRelease release)
    {
        if (release.Size > 0 && new FileInfo(file).Length != release.Size)
        {
            return false;
        }

        if (release.Sha256 is null)
        {
            return true;
        }

        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    internal sealed record ReleaseDto(
        [property: JsonPropertyName("tag_name")] string? TagName,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease,
        [property: JsonPropertyName("html_url")] string? HtmlUrl,
        [property: JsonPropertyName("assets")] List<AssetDto>? Assets);

    internal sealed record AssetDto(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("digest")] string? Digest,
        [property: JsonPropertyName("browser_download_url")] string? DownloadUrl);
}
