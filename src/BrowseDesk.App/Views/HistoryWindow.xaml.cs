using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using BrowseDesk.Core;

namespace BrowseDesk.App.Views;

/// <summary>
/// BrowseDesk's history: search, open (here or in a new tab), delete selected visits (Ctrl/Shift + click, Ctrl+A)
/// and clear the last hour, today or everything.
/// </summary>
public partial class HistoryWindow : Window
{
    private readonly HistoryStore history;
    private readonly Action<string, bool> open;
    private readonly DispatcherTimer searchDelay = new() { Interval = TimeSpan.FromMilliseconds(200) };

    /// <param name="open">Opens an address: (url, in a new tab).</param>
    public HistoryWindow(HistoryStore history, Action<string, bool> open)
    {
        this.history = history;
        this.open = open;
        InitializeComponent();
        searchDelay.Tick += (_, _) =>
        {
            searchDelay.Stop();
            Refresh();
        };
        Loaded += (_, _) =>
        {
            Refresh();
            Search.Focus();
        };
    }

    private void Refresh()
    {
        var visits = history.Search(Search.Text);
        Visits.ItemsSource = visits;
        Count.Text = string.IsNullOrWhiteSpace(Search.Text)
            ? $"{visits.Count} visits"
            : $"{visits.Count} visits match \"{Search.Text.Trim()}\"";
    }

    private IReadOnlyList<HistoryEntry> Selected => [.. Visits.SelectedItems.OfType<HistoryEntry>()];

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        searchDelay.Stop();
        searchDelay.Start();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => DeleteButton.IsEnabled = Visits.SelectedItems.Count > 0;

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        if (Visits.SelectedItem is HistoryEntry entry)
        {
            open(entry.Url, false);
        }
    }

    private void OnOpenNewTab(object sender, RoutedEventArgs e)
    {
        foreach (var entry in Selected)
        {
            open(entry.Url, true);
        }
    }

    private void OnVisitsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OnOpen(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            OnDelete(sender, e);
            e.Handled = true;
        }
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        var selected = Selected;
        if (selected.Count > 0)
        {
            history.Remove(selected);
            Refresh();
        }
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ClearButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void Add(string label, DateTimeOffset? since)
        {
            var item = new MenuItem { Header = label };
            item.Click += (_, _) =>
            {
                if (MessageBox.Show(this, $"Clear {label.ToLowerInvariant()} from the history? This can't be undone.", "BrowseDesk",
                        MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
                {
                    history.Clear(since);
                    Refresh();
                }
            };
            menu.Items.Add(item);
        }

        Add("The last hour", DateTimeOffset.Now.AddHours(-1));
        Add("Today", new DateTimeOffset(DateTime.Today));
        Add("Everything", null);
        menu.IsOpen = true;
    }
}
