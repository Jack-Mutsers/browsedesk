using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BrowseDesk.App.Views;
using BrowseDesk.Core;
using Microsoft.Web.WebView2.Core;

namespace BrowseDesk.App.Services;

/// <summary>
/// The hidden test run (build\ui-smoke.ps1 starts BrowseDesk on a desktop of its own): plays a test tone in a page,
/// captures it while the tab is muted (as "only on the speakers" does), loads a test extension and uBlock Origin Lite,
/// takes screenshots and writes result.json. It never talks to MiniDesk Audio or the speakers.
/// </summary>
public sealed class SmokeRun(MainWindow window, string folder, AppPaths paths)
{
    public async Task RunAsync()
    {
        var result = new Dictionary<string, object?>();
        try
        {
            var tab = window.Current!;
            var site = WriteTestPage();

            // A file:// page counts as cross-origin for captureStream(); a virtual host is a normal origin.
            tab.Core.SetVirtualHostNameToFolderMapping("smoke.test", site, CoreWebView2HostResourceAccessKind.Allow);
            var loaded = new TaskCompletionSource<bool>();
            tab.Core.NavigationCompleted += (_, e) =>
            {
                if (tab.Core.Source.StartsWith("https://smoke.test/", StringComparison.Ordinal))
                {
                    loaded.TrySetResult(e.IsSuccess);
                }
            };
            tab.Navigate("https://smoke.test/index.html");
            result["pageLoaded"] = await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));

            for (var i = 0; i < 50 && !tab.Core.IsDocumentPlayingAudio; i++)
            {
                await Task.Delay(100);
            }

            result["pagePlaysAudio"] = tab.Core.IsDocumentPlayingAudio;

            // Capture while the tab is muted: the capture must still get the full sound.
            tab.Core.IsMuted = true;
            using var capture = new TabCapture(tab.Core);
            var samples = new List<short>();
            capture.Pcm += pcm =>
            {
                for (var i = 0; i + 1 < pcm.Length; i += 2)
                {
                    samples.Add(BitConverter.ToInt16(pcm, i));
                }
            };
            var info = await capture.StartAsync();
            await Task.Delay(3000);
            await capture.StopAsync();
            tab.Core.IsMuted = false;

            var rms = samples.Count == 0 ? 0 : Math.Sqrt(samples.Average(sample => (double)sample * sample)) / short.MaxValue;
            result["captureSampleRate"] = info.SampleRate;
            result["captureTitle"] = info.Title;
            result["capturedSamples"] = samples.Count;
            result["captureRmsWhileMuted"] = Math.Round(rms, 4);

            var profile = tab.Core.Profile;
            var test = await window.Extensions.AddFromPathAsync(profile, WriteTestExtension());
            result["testExtension"] = test.Name;

            var settings = new BrowserSettings();
            await window.Extensions.EnsureUBlockLiteAsync(profile, settings);
            var installed = await window.Extensions.ListAsync(profile);
            result["extensions"] = installed.Select(extension => $"{extension.Name} ({(extension.Extension.IsEnabled ? "on" : "off")})").ToArray();
            result["uBlockLite"] = installed.Any(extension => extension.Name.Contains("uBlock", StringComparison.OrdinalIgnoreCase));

            await Screenshot(tab.Core);

            result["ok"] = (bool)result["pageLoaded"]! && (bool)result["pagePlaysAudio"]! && rms > 0.02
                && installed.Any(extension => extension.Name == "BrowseDesk smoke test") && (bool)result["uBlockLite"]!;
        }
        catch (Exception exception)
        {
            result["ok"] = false;
            result["error"] = exception.ToString();
            paths.Write("Smoke run: " + exception);
        }

        await File.WriteAllTextAsync(Path.Combine(folder, "result.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Application.Current.Shutdown();
    }

    /// <summary>A page that plays a 440 Hz tone in a loop; returns its folder.</summary>
    private string WriteTestPage()
    {
        var site = Path.Combine(folder, "site");
        Directory.CreateDirectory(site);

        const int rate = 48000;
        using (var wav = new BinaryWriter(File.Create(Path.Combine(site, "tone.wav"))))
        {
            const int samples = rate * 2;
            wav.Write("RIFF"u8);
            wav.Write(36 + samples * 2);
            wav.Write("WAVEfmt "u8);
            wav.Write(16);
            wav.Write((short)1);
            wav.Write((short)1);
            wav.Write(rate);
            wav.Write(rate * 2);
            wav.Write((short)2);
            wav.Write((short)16);
            wav.Write("data"u8);
            wav.Write(samples * 2);
            for (var i = 0; i < samples; i++)
            {
                wav.Write((short)(Math.Sin(2 * Math.PI * 440 * i / rate) * 12000));
            }
        }

        var page = Path.Combine(site, "index.html");
        File.WriteAllText(page, """
            <!doctype html>
            <title>BrowseDesk smoke test</title>
            <h1>BrowseDesk smoke test</h1>
            <audio id="tone" src="tone.wav" loop autoplay controls></audio>
            <script>document.getElementById('tone').play();</script>
            """);

        return site;
    }

    private string WriteTestExtension()
    {
        var extension = Path.Combine(folder, "test-extension");
        Directory.CreateDirectory(extension);
        File.WriteAllText(Path.Combine(extension, "manifest.json"), """
            {
              "manifest_version": 3,
              "name": "BrowseDesk smoke test",
              "version": "1.0",
              "action": { "default_popup": "popup.html" }
            }
            """);
        File.WriteAllText(Path.Combine(extension, "popup.html"), "<!doctype html><p>Smoke test extension</p>");

        return extension;
    }

    private async Task Screenshot(CoreWebView2 core)
    {
        await using (var page = File.Create(Path.Combine(folder, "page.png")))
        {
            await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, page);
        }

        var content = (FrameworkElement)window.Content;
        var dpi = VisualTreeHelper.GetDpi(window);
        var bitmap = new RenderTargetBitmap((int)(content.ActualWidth * dpi.DpiScaleX), (int)(content.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        await using var file = File.Create(Path.Combine(folder, "window.png"));
        encoder.Save(file);
    }
}
