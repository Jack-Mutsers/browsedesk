using System.Text.Json;

namespace BrowseDesk.Core;

/// <summary>One visit to a page.</summary>
public sealed record HistoryEntry(DateTimeOffset VisitedAt, string Url, string Title);

/// <summary>
/// BrowseDesk's own history (WebView2 keeps none it can show): every visited page with its title and time, newest
/// first, kept as JSON in the app's data folder. A reload or an in-page change of the same address adds no new
/// visit; at most <see cref="MaxEntries"/> visits are kept (fewer when given).
/// </summary>
public sealed class HistoryStore(string path, TimeProvider? clock = null, int maxEntries = HistoryStore.MaxEntries)
{
    public const int MaxEntries = 20_000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly Lock gate = new();
    private List<HistoryEntry>? entries;

    /// <summary>Records a visit; a repeat of the newest address only refreshes its title.</summary>
    public void Visit(string url, string title)
    {
        if (!IsRecorded(url))
        {
            return;
        }

        lock (gate)
        {
            var all = Load();
            if (all.Count > 0 && all[0].Url == url)
            {
                all[0] = all[0] with { Title = string.IsNullOrWhiteSpace(title) ? all[0].Title : title };
            }
            else
            {
                all.Insert(0, new HistoryEntry(time.GetUtcNow(), url, string.IsNullOrWhiteSpace(title) ? url : title));
                if (all.Count > maxEntries)
                {
                    all.RemoveRange(maxEntries, all.Count - maxEntries);
                }
            }

            Save(all);
        }
    }

    /// <summary>Gives the newest visit of <paramref name="url"/> its page title once that is known.</summary>
    public void UpdateTitle(string url, string title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        lock (gate)
        {
            var all = Load();
            var index = all.FindIndex(entry => entry.Url == url);
            if (index >= 0 && all[index].Title != title)
            {
                all[index] = all[index] with { Title = title };
                Save(all);
            }
        }
    }

    /// <summary>Visits newest first; with a query, those whose title or address contains every word of it.</summary>
    public IReadOnlyList<HistoryEntry> Search(string? query = null)
    {
        var words = (query ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lock (gate)
        {
            return [.. Load().Where(entry => words.All(word =>
                entry.Title.Contains(word, StringComparison.OrdinalIgnoreCase) || entry.Url.Contains(word, StringComparison.OrdinalIgnoreCase)))];
        }
    }

    public void Remove(IEnumerable<HistoryEntry> remove)
    {
        var set = remove.ToHashSet();
        lock (gate)
        {
            var all = Load();
            all.RemoveAll(set.Contains);
            Save(all);
        }
    }

    /// <summary>Removes the visits since <paramref name="since"/>, or everything when it is null.</summary>
    public void Clear(DateTimeOffset? since = null)
    {
        lock (gate)
        {
            var all = Load();
            all.RemoveAll(entry => since is null || entry.VisitedAt >= since);
            Save(all);
        }
    }

    /// <summary>Internal pages (a new tab, extension pages, view-source) are not history.</summary>
    public static bool IsRecorded(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("file://", StringComparison.OrdinalIgnoreCase);

    private List<HistoryEntry> Load()
    {
        if (entries is null)
        {
            try
            {
                entries = File.Exists(path) ? JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(path), Json) ?? [] : [];
            }
            catch (JsonException)
            {
                entries = [];
            }
        }

        return entries;
    }

    private void Save(List<HistoryEntry> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(all, Json));
        File.Move(temporary, path, overwrite: true);
    }
}
