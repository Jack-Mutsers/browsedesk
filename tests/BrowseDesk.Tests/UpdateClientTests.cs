using System.Net;
using System.Security.Cryptography;
using BrowseDesk.Core.Updates;

namespace BrowseDesk.Tests;

public class UpdateClientTests : IDisposable
{
    private static readonly byte[] Setup = "pretend installer"u8.ToArray();
    private readonly string folder = Path.Combine(Path.GetTempPath(), "browsedesk-update-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static string Release(string tag, string? digest = null, bool draft = false, string asset = "BrowseDesk-0.1.4-win-x64-setup.exe") => $$"""
        { "tag_name": "{{tag}}", "draft": {{(draft ? "true" : "false")}}, "prerelease": false, "html_url": "https://github.com/Jack-Mutsers/browsedesk/releases/tag/{{tag}}",
          "assets": [
            { "name": "BrowseDesk-0.1.4-win-x64-portable.zip", "size": 10, "browser_download_url": "https://example.test/zip" },
            { "name": "{{asset}}", "size": {{Setup.Length}}, "digest": {{(digest is null ? "null" : $"\"{digest}\"")}}, "browser_download_url": "https://example.test/setup" }
          ] }
        """;

    private static UpdateClient Client(Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        new(new HttpClient(new FakeHttp((request, _) => answer(request))) { BaseAddress = new Uri("https://api.github.com/") });

    private static string Sha(byte[] data) => "sha256:" + Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    [Fact]
    public async Task TheLatestReleaseGivesItsVersionAndInstaller()
    {
        var client = Client(request => request.RequestUri!.AbsolutePath == "/repos/Jack-Mutsers/browsedesk/releases/latest"
            ? FakeHttp.Json(Release("v0.1.4", Sha(Setup)))
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        var release = await client.LatestAsync();

        Assert.NotNull(release);
        Assert.Equal(new Version(0, 1, 4), release.Version);
        Assert.Equal("BrowseDesk-0.1.4-win-x64-setup.exe", release.SetupName);
        Assert.Equal("https://example.test/setup", release.SetupUrl);
    }

    [Fact]
    public async Task NoReleaseYetIsNoUpdate()
    {
        var client = Client(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

        Assert.Null(await client.LatestAsync());
    }

    [Fact]
    public async Task AReleaseWithoutInstallerIsNoUpdate()
    {
        var client = Client(_ => FakeHttp.Json(Release("v0.1.4", asset: "notes.txt")));

        Assert.Null(await client.LatestAsync());
    }

    [Theory]
    [InlineData("v0.1.4", "0.1.4")]
    [InlineData("0.2.0", "0.2.0")]
    [InlineData("v0.1.4-beta", null)]
    [InlineData("latest", null)]
    public void TagsAreVersions(string tag, string? expected) =>
        Assert.Equal(expected is null ? null : Version.Parse(expected), UpdateClient.ParseVersion(tag));

    [Theory]
    [InlineData("0.1.3.0", "0.1.4", true)]
    [InlineData("0.1.4.0", "0.1.4", false)]
    [InlineData("0.2.0.0", "0.1.9", false)]
    public void OnlyANewerVersionIsAnUpdate(string current, string latest, bool newer) =>
        Assert.Equal(newer, UpdateClient.IsNewer(Version.Parse(current), Version.Parse(latest)));

    [Fact]
    public async Task TheDownloadIsKeptWhenItsChecksumMatches()
    {
        var client = Client(request => request.RequestUri!.Host == "example.test"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Setup) }
            : FakeHttp.Json(Release("v0.1.4", Sha(Setup))));
        var release = (await client.LatestAsync())!;

        var file = await client.DownloadAsync(release, folder);

        Assert.Equal(Setup, await File.ReadAllBytesAsync(file));
        Assert.False(File.Exists(file + ".partial"));
    }

    [Fact]
    public async Task ADownloadWithAnotherChecksumIsThrownAway()
    {
        var client = Client(request => request.RequestUri!.Host == "example.test"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("tampered installer"u8.ToArray()[..Setup.Length]) }
            : FakeHttp.Json(Release("v0.1.4", Sha(Setup))));
        var release = (await client.LatestAsync())!;

        await Assert.ThrowsAsync<UpdateException>(() => client.DownloadAsync(release, folder));

        Assert.Empty(Directory.GetFiles(folder));
    }
}
