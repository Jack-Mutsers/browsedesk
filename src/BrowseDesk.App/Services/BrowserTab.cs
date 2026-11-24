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

    /// <summary>Opens YouTube links without their automatic Mix (<see cref="YouTubeMix"/>).</summary>
    public bool BlockYouTubeMixes { get; set; }

    public async Task InitializeAsync(CoreWebView2Environment environment)
    {
        await View.EnsureCoreWebView2Async(environment);
        Core.Settings.IsStatusBarEnabled = true;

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

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (!EqualityComparer<T>.Default.Equals(field, value))
        {
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
