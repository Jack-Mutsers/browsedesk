using System.ComponentModel;
using System.Runtime.CompilerServices;
using BrowseDesk.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace BrowseDesk.App.Services;

/// <summary>One browser tab: its WebView2 and what the tab strip and toolbar show about it.</summary>
public sealed class BrowserTab : INotifyPropertyChanged
{
    private string title = "New tab";
    private string? url;
    private bool isLoading;
    private bool isAudible;
    private bool isStreaming;

    public BrowserTab()
    {
        View = new WebView2 { DefaultBackgroundColor = System.Drawing.Color.Transparent };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public WebView2 View { get; }

    public CoreWebView2 Core => View.CoreWebView2;

    public string Title { get => title; private set => Set(ref title, value); }

    public string? Url { get => url; private set => Set(ref url, value); }

    public bool IsLoading { get => isLoading; private set => Set(ref isLoading, value); }

    /// <summary>The tab plays sound (shown as a speaker in its header).</summary>
    public bool IsAudible { get => isAudible; private set => Set(ref isAudible, value); }

    /// <summary>The tab streams to speakers through MiniStream.</summary>
    public bool IsStreaming { get => isStreaming; set => Set(ref isStreaming, value); }

    /// <summary>This tab's own outputs: its speakers and where it sounds on this PC.</summary>
    public BrowseDesk.Core.Outputs.AppOutputs Outputs { get; set; } = new();

    /// <summary>Sends this tab to its outputs (each tab streams on its own; several can at once).</summary>
    public TabSource? Source { get; set; }

    /// <summary>Opens YouTube links without their automatic Mix (<see cref="YouTubeMix"/>).</summary>
    public bool BlockYouTubeMixes { get; set; }

    public async Task InitializeAsync(CoreWebView2Environment environment)
    {
        await View.EnsureCoreWebView2Async(environment);
        Core.Settings.IsStatusBarEnabled = true;

        // Lets MiniStream find players that are never put in the page (Assets/media-tracker.js).
        await Core.AddScriptToExecuteOnDocumentCreatedAsync(MediaTrackerScript.Value);

        Core.DocumentTitleChanged += (_, _) => Title = string.IsNullOrWhiteSpace(Core.DocumentTitle) ? Core.Source : Core.DocumentTitle;
        Core.SourceChanged += (_, _) =>
        {
            Url = Core.Source;

            // YouTube moves to the next video inside the page (no NavigationStarting): open it again without the Mix.
            if (BlockYouTubeMixes && YouTubeMix.Strip(Core.Source) is { } clean)
            {
                View.Dispatcher.BeginInvoke(() => Core.Navigate(clean));
            }
        };
        Core.NavigationStarting += (_, e) =>
        {
            IsLoading = true;
            if (BlockYouTubeMixes && YouTubeMix.Strip(e.Uri) is { } clean)
            {
                e.Cancel = true;
                View.Dispatcher.BeginInvoke(() => Core.Navigate(clean));
            }
        };
        Core.NavigationCompleted += (_, _) => IsLoading = false;
        Core.IsDocumentPlayingAudioChanged += (_, _) => IsAudible = Core.IsDocumentPlayingAudio;
    }

    public void Navigate(string address) => Core.Navigate(address);

    /// <summary>
    /// "Keep YouTube playing": answers YouTube's "Video paused. Continue watching?" (Assets/youtube-keep-playing.js) on
    /// every page from now on, and on the open page at once. Off: new pages don't get it and the open page stops.
    /// </summary>
    public async Task SetKeepYouTubePlayingAsync(bool keepPlaying)
    {
        if (keepPlaying && keepPlayingScriptId is null)
        {
            keepPlayingScriptId = await Core.AddScriptToExecuteOnDocumentCreatedAsync(KeepPlayingScript.Value);
            await Core.ExecuteScriptAsync("window.__browseDeskKeepPlayingOff = false;\n" + KeepPlayingScript.Value);
        }
        else if (!keepPlaying && keepPlayingScriptId is not null)
        {
            Core.RemoveScriptToExecuteOnDocumentCreated(keepPlayingScriptId);
            keepPlayingScriptId = null;
            await Core.ExecuteScriptAsync("window.__browseDeskKeepPlayingOff = true;");
        }
    }

    /// <summary>
    /// "Skip YouTube repeats": a music video that plays its tracklist a second time moves on to the next video where
    /// the songs start over (Assets/youtube-skip-repeats.js). On and off like <see cref="SetKeepYouTubePlayingAsync"/>.
    /// </summary>
    public async Task SetSkipYouTubeRepeatsAsync(bool skip)
    {
        if (skip && skipRepeatsScriptId is null)
        {
            skipRepeatsScriptId = await Core.AddScriptToExecuteOnDocumentCreatedAsync(SkipRepeatsScript.Value);
            await Core.ExecuteScriptAsync("window.__browseDeskSkipRepeatsOff = false;\n" + SkipRepeatsScript.Value);
        }
        else if (!skip && skipRepeatsScriptId is not null)
        {
            Core.RemoveScriptToExecuteOnDocumentCreated(skipRepeatsScriptId);
            skipRepeatsScriptId = null;
            await Core.ExecuteScriptAsync("window.__browseDeskSkipRepeatsOff = true;");
        }
    }

    private static readonly Lazy<string> KeepPlayingScript = new(() => ReadAsset("youtube-keep-playing.js"));

    private static readonly Lazy<string> SkipRepeatsScript = new(() => ReadAsset("youtube-skip-repeats.js"));

    private static readonly Lazy<string> MediaTrackerScript = new(() => ReadAsset("media-tracker.js"));

    private static string ReadAsset(string name)
    {
        using var stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!;
        return new System.IO.StreamReader(stream).ReadToEnd();
    }

    private string? keepPlayingScriptId;
    private string? skipRepeatsScriptId;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, value))
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
