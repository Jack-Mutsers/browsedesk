using System.IO.Compression;
using System.Net;
using System.Text;
using BrowseDesk.Core;
using BrowseDesk.Core.Extensions;
using BrowseDesk.Core.MiniStream;

namespace BrowseDesk.Tests;

public class AddressInputTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc", "https://www.youtube.com/watch?v=abc")]
    [InlineData("youtube.com", "https://youtube.com")]
    [InlineData("www.example.org/path?x=1", "https://www.example.org/path?x=1")]
    [InlineData("minidesk.test", "http://minidesk.test")]
    [InlineData("localhost:8000/admin", "http://localhost:8000/admin")]
    [InlineData("192.168.1.21:8008", "http://192.168.1.21:8008")]
    [InlineData("about:blank", "about:blank")]
    [InlineData("chrome-extension://abc/popup.html", "chrome-extension://abc/popup.html")]
    [InlineData("", "about:blank")]
    public void RecognisesAddresses(string input, string url) => Assert.Equal(url, AddressInput.ToUrl(input));

    [Theory]
    [InlineData("lofi hip hop radio", "https://duckduckgo.com/?q=lofi%20hip%20hop%20radio")]
    [InlineData("wp_site", "https://duckduckgo.com/?q=wp_site")]
    [InlineData("what is 2+2?", "https://duckduckgo.com/?q=what%20is%202%2B2%3F")]
    public void SearchesEverythingElse(string input, string url) => Assert.Equal(url, AddressInput.ToUrl(input));

    [Fact]
    public void UsesTheChosenSearchEngine() =>
        Assert.Equal("https://www.google.com/search?q=nest%20mini", AddressInput.ToUrl("nest mini", "https://www.google.com/search?q={0}"));

    [Fact]
    public void ShowsNothingForAnEmptyTab()
    {
        Assert.Equal(string.Empty, AddressInput.Display("about:blank"));
        Assert.Equal("https://x.test/", AddressInput.Display("https://x.test/"));
    }
}

public sealed class ExtensionPackageTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"browsedesk-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static byte[] Zip(params (string Name, string Content)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
        }

        return stream.ToArray();
    }

    private const string Manifest = """
        {
          // comments are allowed in manifests
          "manifest_version": 3,
          "name": "uBlock Origin Lite",
          "version": "2026.11.1",
          "action": { "default_popup": "popup.html" },
          "options_ui": { "page": "dashboard.html" },
        }
        """;

    [Fact]
    public void ReadsTheZipInsideACrx3()
    {
        var zip = Zip(("manifest.json", Manifest));
        var header = new byte[] { 1, 2, 3, 4, 5 };
        byte[] crx = [.. "Cr24"u8, 3, 0, 0, 0, (byte)header.Length, 0, 0, 0, .. header, .. zip];

        Assert.Equal(zip, ExtensionPackage.ZipFromCrx(crx));
        Assert.Equal(zip, ExtensionPackage.ZipFromCrx(zip));
    }

    [Fact]
    public void ReadsTheZipInsideACrx2()
    {
        var zip = Zip(("manifest.json", Manifest));
        byte[] crx = [.. "Cr24"u8, 2, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0, 9, 9, 8, 8, 8, .. zip];

        Assert.Equal(zip, ExtensionPackage.ZipFromCrx(crx));
    }

    [Fact]
    public void RefusesOtherFiles() =>
        Assert.Throws<InvalidDataException>(() => ExtensionPackage.ZipFromCrx(Encoding.ASCII.GetBytes("not an extension")));

    [Fact]
    public void UnpacksAndReadsTheManifest()
    {
        ExtensionPackage.Unpack(Zip(("manifest.json", Manifest), ("js/popup.js", "//")), folder);

        Assert.True(File.Exists(Path.Combine(folder, "js", "popup.js")));
        Assert.Equal(new ExtensionManifest("uBlock Origin Lite", "2026.11.1", "popup.html", "dashboard.html"), ExtensionPackage.ReadManifest(folder));
    }

    [Fact]
    public void LiftsAnExtensionOutOfItsTopFolder()
    {
        ExtensionPackage.Unpack(Zip(("uBOLite/manifest.json", Manifest), ("uBOLite/popup.html", "<p>")), folder);

        Assert.True(File.Exists(Path.Combine(folder, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(folder, "popup.html")));
    }

    [Fact]
    public void RefusesPathsOutsideTheFolder() =>
        Assert.Throws<InvalidDataException>(() => ExtensionPackage.Unpack(Zip(("../evil.txt", "x")), folder));

    [Fact]
    public void ReadsManifestVersion2Popups()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "manifest.json"), """{ "name": "Old", "browser_action": { "default_popup": "p.html" }, "options_page": "o.html" }""");

        Assert.Equal(new ExtensionManifest("Old", "0", "p.html", "o.html"), ExtensionPackage.ReadManifest(folder));
    }

    [Theory]
    [InlineData("https://chromewebstore.google.com/detail/ublock-origin-lite/ddkjiahejlhfcafbddmgiahcphecmpfh", "ddkjiahejlhfcafbddmgiahcphecmpfh")]
    [InlineData("ddkjiahejlhfcafbddmgiahcphecmpfh", "ddkjiahejlhfcafbddmgiahcphecmpfh")]
    [InlineData("https://chromewebstore.google.com/detail/x/ddkjiahejlhfcafbddmgiahcphecmpfh?hl=nl", "ddkjiahejlhfcafbddmgiahcphecmpfh")]
    [InlineData("https://addons.mozilla.org/firefox/addon/ublock-origin/", null)]
    public void FindsTheChromeWebStoreId(string input, string? id) => Assert.Equal(id, ExtensionPackage.ChromeWebStoreId(input));

    [Fact]
    public void BuildsTheChromeWebStoreDownloadUrl() =>
        Assert.Equal(
            "https://clients2.google.com/service/update2/crx?response=redirect&prodversion=158.0.4370.33&acceptformat=crx2,crx3&x=id%3Dddkjiahejlhfcafbddmgiahcphecmpfh%26uc",
            ExtensionPackage.ChromeWebStoreDownloadUrl("ddkjiahejlhfcafbddmgiahcphecmpfh", "158.0.4370.33"));

    [Fact]
    public void PicksTheChromiumPackageOfAUBlockLiteRelease()
    {
        const string release = """
            { "tag_name": "2026.11.20.1234", "assets": [
              { "name": "uBOLite_2026.11.20.1234.firefox.mv3.xpi", "browser_download_url": "https://github.test/ff.xpi" },
              { "name": "uBOLite_2026.11.20.1234.chromium.mv3.zip", "browser_download_url": "https://github.test/chromium.zip" }
            ] }
            """;

        Assert.Equal(("2026.11.20.1234", "https://github.test/chromium.zip"), ExtensionPackage.UBlockLiteAsset(release));
        Assert.Null(ExtensionPackage.UBlockLiteAsset("""{ "tag_name": "x", "assets": [] }"""));
    }
}

public sealed class BrowserSettingsTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"browsedesk-settings-{Guid.NewGuid():N}", "settings.json");

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);

    [Fact]
    public void RoundTripsAndToleratesDamage()
    {
        new BrowserSettings { OpenTabs = ["https://a.test/", "https://b.test/"], SelectedTab = 1, OnlyOnSpeakers = false, SelectedSpeakers = ["mini-1"] }.Save(path);

        var loaded = BrowserSettings.Load(path);
        Assert.Equal(["https://a.test/", "https://b.test/"], loaded.OpenTabs);
        Assert.Equal(1, loaded.SelectedTab);
        Assert.False(loaded.OnlyOnSpeakers);
        Assert.Equal(["mini-1"], loaded.SelectedSpeakers);

        File.WriteAllText(path, "{ broken");
        Assert.True(BrowserSettings.Load(path).OnlyOnSpeakers);
    }
}

public class AudioEngineClientTests
{
    private sealed class FakeHelper(Func<HttpRequestMessage, string?, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Header, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery, request.Headers.TryGetValues(AudioEngineClient.KeyHeader, out var values) ? values.Single() : null, body));

            return answer(request, body);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static (AudioEngineClient Client, FakeHelper Helper) Create(Func<HttpRequestMessage, string?, HttpResponseMessage> answer)
    {
        var helper = new FakeHelper(answer);
        var http = new HttpClient(helper) { BaseAddress = new Uri("http://127.0.0.1:47802") };
        http.DefaultRequestHeaders.Add(AudioEngineClient.KeyHeader, "1");

        return (new AudioEngineClient(http), helper);
    }

    [Fact]
    public async Task ReadsSpeakersAndTheirStatus()
    {
        var (client, helper) = Create((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/speakers" => Json("""[{"id":"mini-1","name":"Ontwikkelaars","model":"Google Nest Mini","host":"192.168.1.21","port":8009,"streamId":null}]"""),
            _ => Json("""{"volume":0.3,"muted":false,"appId":"CC32E753","appName":"Spotify","mediaState":"PLAYING","mediaTitle":"Glint","mediaArtist":"Fellowship","mediaUrl":"spotify:track:x"}"""),
        });

        var speakers = await client.SpeakersAsync();
        var status = await client.SpeakerStatusAsync("mini-1");

        Assert.Equal("Ontwikkelaars", Assert.Single(speakers).Name);
        Assert.Equal(new SpeakerStatus(0.3, false, "CC32E753", "Spotify", "PLAYING", "Glint", "Fellowship", "spotify:track:x"), status);
        Assert.All(helper.Requests, request => Assert.Equal("1", request.Header));
    }

    [Fact]
    public async Task StartsATabStreamAndCastsIt()
    {
        var (client, helper) = Create((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/ingest" => Json("""{"id":"s1","name":"Lofi","title":"Lofi","artist":"Lofi Girl","url":"http://pc:47803/listen/t.mp3","ingestUrl":"ws://127.0.0.1:47802/ingest/k","listeners":0}"""),
            _ => Json("""{"stream":{},"results":[{"id":"mini-1","ok":true},{"id":"gone","ok":false,"message":"That speaker is unknown."}]}"""),
        });

        var stream = await client.StartIngestAsync("Lofi", "Lofi Girl", 48000, 2);
        var results = await client.CastAsync(stream.Id, ["mini-1", "gone"]);

        Assert.Equal("ws://127.0.0.1:47802/ingest/k", stream.IngestUrl);
        Assert.Equal("""{"name":"Lofi","artist":"Lofi Girl","sampleRate":48000,"channels":2}""", helper.Requests[0].Body);
        Assert.Equal("""{"speakerIds":["mini-1","gone"]}""", helper.Requests[1].Body);
        Assert.Equal([true, false], results.Select(result => result.Ok));
        Assert.Equal("That speaker is unknown.", results[1].Message);
    }

    [Fact]
    public async Task SendsOnlyTheVolumeFieldsGiven()
    {
        var (client, helper) = Create((_, _) => Json("""{"volume":0.45,"muted":true}"""));

        var status = await client.SetVolumeAsync("mini 1", null, true);

        Assert.Equal("/speakers/mini%201/volume", helper.Requests[0].Path);
        Assert.Equal("""{"muted":true}""", helper.Requests[0].Body);
        Assert.True(status.Muted);
    }

    [Fact]
    public async Task ReportsTheHelpersErrorMessage()
    {
        var (client, _) = Create((_, _) => Json("""{"message":"Cannot reach 192.168.1.21:8009."}""", HttpStatusCode.BadGateway));

        var error = await Assert.ThrowsAsync<AudioEngineException>(() => client.SpeakerStatusAsync("mini-1"));
        Assert.Equal("Cannot reach 192.168.1.21:8009.", error.Message);
    }

    [Fact]
    public async Task SaysWhenTheHelperIsNotRunning()
    {
        var (client, _) = Create((_, _) => throw new HttpRequestException("refused"));

        Assert.False(await client.IsRunningAsync());
        var error = await Assert.ThrowsAsync<AudioEngineException>(() => client.SpeakersAsync());
        Assert.Equal("The audio engine of BrowseDesk is not running.", error.Message);
    }

    [Fact]
    public async Task HandlesEmptyAnswers()
    {
        var (client, helper) = Create((_, _) => new HttpResponseMessage(HttpStatusCode.NoContent));

        await client.StopSpeakerAsync("mini-1");
        await client.StopStreamAsync("s1");

        Assert.Equal([HttpMethod.Post, HttpMethod.Delete], helper.Requests.Select(request => request.Method));
    }
}

public class YouTubeMixTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc&list=RDabc&start_radio=1", "https://www.youtube.com/watch?v=abc")]
    [InlineData("https://www.youtube.com/watch?v=abc&list=RDMMabc&index=3&pp=xyz", "https://www.youtube.com/watch?v=abc")]
    [InlineData("https://www.youtube.com/watch?v=abc&start_radio=1&t=42s", "https://www.youtube.com/watch?v=abc&t=42s")]
    [InlineData("https://m.youtube.com/watch?v=abc&list=RDabc#comments", "https://m.youtube.com/watch?v=abc#comments")]
    [InlineData("https://youtu.be/abc?list=RDabc&start_radio=1", "https://youtu.be/abc")]
    public void StripsTheMix(string url, string expected) => Assert.Equal(expected, YouTubeMix.Strip(url));

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc")]
    [InlineData("https://www.youtube.com/watch?v=abc&list=PLmine&index=2")]
    [InlineData("https://www.youtube.com/")]
    [InlineData("https://music.youtube.com/watch?v=abc&list=RDAMVMabc")]
    [InlineData("https://example.com/watch?v=abc&start_radio=1")]
    [InlineData("about:blank")]
    [InlineData(null)]
    public void LeavesOtherLinksAlone(string? url) => Assert.Null(YouTubeMix.Strip(url));
}
