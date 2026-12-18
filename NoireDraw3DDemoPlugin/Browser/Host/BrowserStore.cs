using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using NoireLib.BrowserHost;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// Bookmarks and history, one JSON file each in the data directory, shared by every surface of the host.
internal sealed class BrowserStore
{
    private const int MaxHistory = 5000;

    private readonly string bookmarksPath;
    private readonly string historyPath;
    private readonly string settingsPath;
    private readonly object sync = new();
    private readonly List<Bookmark> bookmarks = new();
    private readonly List<Visit> history = new();
    private Dictionary<string, string> settings = new(StringComparer.OrdinalIgnoreCase);

    public static readonly (string Key, string Title, string Url)[] SearchEngines =
    [
        ("duckduckgo", "DuckDuckGo", "https://duckduckgo.com/?q={q}"),
        ("brave", "Brave Search", "https://search.brave.com/search?q={q}"),
        ("google", "Google", "https://www.google.com/search?q={q}"),
        ("bing", "Bing", "https://www.bing.com/search?q={q}"),
        ("startpage", "Startpage", "https://www.startpage.com/do/search?q={q}"),
        ("qwant", "Qwant", "https://www.qwant.com/?q={q}"),
    ];

    public sealed class Bookmark
    {
        [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
        [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
    }

    public sealed class Visit
    {
        [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
        [JsonPropertyName("title")] public string Title { get; set; } = string.Empty;
        [JsonPropertyName("time")] public long Time { get; set; }
    }

    public BrowserStore(string directory)
    {
        Directory.CreateDirectory(directory);
        bookmarksPath = Path.Combine(directory, "bookmarks.json");
        historyPath = Path.Combine(directory, "history.json");
        settingsPath = Path.Combine(directory, "settings.json");
        Load(bookmarksPath, bookmarks);
        Load(historyPath, history);
        try
        {
            if (File.Exists(settingsPath))
                settings = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(settingsPath)) ?? settings;
        }
        catch (Exception ex)
        {
            HostLog.Warn($"settings.json unreadable, defaults in use: {ex.Message}");
        }
    }

    public string Setting(string key, string fallback)
    {
        lock (sync)
            return settings.TryGetValue(key, out var v) && v.Length > 0 ? v : fallback;
    }

    public void SetSetting(string key, string value)
    {
        lock (sync)
        {
            settings[key] = value;
            try
            {
                File.WriteAllText(settingsPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                HostLog.Warn($"settings.json not saved: {ex.Message}");
            }
        }

        Changed?.Invoke();
    }

    public Dictionary<string, string> AllSettings()
    {
        lock (sync)
            return new Dictionary<string, string>(settings, StringComparer.OrdinalIgnoreCase);
    }

    public string SearchUrl(string query)
    {
        var key = Setting("search", "duckduckgo");
        var template = SearchEngines[0].Url;
        foreach (var e in SearchEngines)
        {
            if (e.Key == key)
                template = e.Url;
        }

        return template.Replace("{q}", Uri.EscapeDataString(query));
    }

    public event Action? Changed;

    public List<Bookmark> Bookmarks
    {
        get
        {
            lock (sync)
                return new List<Bookmark>(bookmarks);
        }
    }

    public bool IsBookmarked(string url)
    {
        lock (sync)
            return bookmarks.Exists(b => b.Url == url);
    }

    // Adds when absent, removes when present. Returns whether it is now a bookmark.
    public bool ToggleBookmark(string url, string title)
    {
        if (string.IsNullOrEmpty(url) || url.StartsWith("noire://", StringComparison.OrdinalIgnoreCase))
            return false;

        bool added;
        lock (sync)
        {
            var index = bookmarks.FindIndex(b => b.Url == url);
            if (index >= 0)
            {
                bookmarks.RemoveAt(index);
                added = false;
            }
            else
            {
                bookmarks.Add(new Bookmark { Url = url, Title = title });
                added = true;
            }

            Save(bookmarksPath, bookmarks);
        }

        Changed?.Invoke();
        return added;
    }

    public void RemoveBookmark(string url)
    {
        lock (sync)
        {
            if (bookmarks.RemoveAll(b => b.Url == url) == 0)
                return;
            Save(bookmarksPath, bookmarks);
        }

        Changed?.Invoke();
    }

    // A page reached; a title arriving later updates the newest visit of that page.
    public void Visited(string url, string title)
    {
        if (string.IsNullOrEmpty(url) || url.StartsWith("noire://", StringComparison.OrdinalIgnoreCase) || url == "about:blank")
            return;

        lock (sync)
        {
            var last = history.Count > 0 ? history[^1] : null;
            if (last != null && last.Url == url)
            {
                if (title.Length > 0)
                    last.Title = title;
                last.Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            else
            {
                history.Add(new Visit { Url = url, Title = title, Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                if (history.Count > MaxHistory)
                    history.RemoveRange(0, history.Count - MaxHistory);
            }

            Save(historyPath, history);
        }
    }

    public void Titled(string url, string title)
    {
        if (title.Length == 0)
            return;

        lock (sync)
        {
            for (var i = history.Count - 1; i >= Math.Max(0, history.Count - 20); i--)
            {
                if (history[i].Url != url)
                    continue;

                history[i].Title = title;
                Save(historyPath, history);
                return;
            }
        }
    }

    // Newest first. Distinct keeps the newest visit of each page.
    public List<Visit> History(int limit, bool distinct)
    {
        var result = new List<Visit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        lock (sync)
        {
            for (var i = history.Count - 1; i >= 0 && result.Count < limit; i--)
            {
                var visit = history[i];
                if (distinct && !seen.Add(visit.Url))
                    continue;
                result.Add(visit);
            }
        }

        return result;
    }

    public void ClearHistory()
    {
        lock (sync)
        {
            history.Clear();
            Save(historyPath, history);
        }
    }

    private static void Load<T>(string path, List<T> into)
    {
        try
        {
            if (!File.Exists(path))
                return;

            var items = JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path));
            if (items != null)
                into.AddRange(items);
        }
        catch (Exception ex)
        {
            HostLog.Warn($"{Path.GetFileName(path)} unreadable, starting empty: {ex.Message}");
        }
    }

    private static void Save<T>(string path, List<T> items)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(items));
        }
        catch (Exception ex)
        {
            HostLog.Warn($"{Path.GetFileName(path)} not saved: {ex.Message}");
        }
    }
}
