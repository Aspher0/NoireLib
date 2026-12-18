using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using NoireLib.BrowserHost;

namespace NoireDraw3DDemoPlugin.Browser.Host.Shields;

// What the shields do on a site, as Brave presents them: a global default and per-site overrides, saved as JSON.
internal sealed class SiteShields
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;

    // "standard" blocks third-party ads and trackers; "aggressive" blocks first-party matches too; "off" nothing.
    [JsonPropertyName("adblock")] public string AdBlock { get; set; } = "standard";

    [JsonPropertyName("scripts")] public bool BlockScripts { get; set; }

    // "all", "third-party" (blocked), "none" (all blocked).
    [JsonPropertyName("cookies")] public string Cookies { get; set; } = "third-party";

    [JsonPropertyName("https")] public bool UpgradeHttps { get; set; } = true;

    public SiteShields Clone() => new() { Enabled = Enabled, AdBlock = AdBlock, BlockScripts = BlockScripts, Cookies = Cookies, UpgradeHttps = UpgradeHttps };
}

internal sealed class ShieldsSettings
{
    private readonly string path;
    private readonly object sync = new();
    private Data data = new();

    private sealed class Data
    {
        [JsonPropertyName("default")] public SiteShields Default { get; set; } = new();
        [JsonPropertyName("sites")] public Dictionary<string, SiteShields> Sites { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        [JsonPropertyName("lists")] public List<string> Lists { get; set; } = new(); // extra catalog uuids
    }

    public ShieldsSettings(string directory)
    {
        Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "shields.json");
        try
        {
            if (File.Exists(path))
                data = JsonSerializer.Deserialize<Data>(File.ReadAllText(path)) ?? new Data();
        }
        catch (Exception ex)
        {
            HostLog.Warn($"shields.json unreadable, defaults in use: {ex.Message}");
        }
    }

    public event Action? Changed;

    public SiteShields Default
    {
        get
        {
            lock (sync)
                return data.Default.Clone();
        }
    }

    public List<string> ExtraLists
    {
        get
        {
            lock (sync)
                return new List<string>(data.Lists);
        }
    }

    // The site of a URL: its registrable domain, so sub-domains share the setting.
    public static string SiteOf(string url) => AdBlockFilter.SiteOf(AdBlockFilter.HostOfUrl(url));

    public SiteShields For(string url)
    {
        var site = SiteOf(url);
        lock (sync)
            return data.Sites.TryGetValue(site, out var s) ? s.Clone() : data.Default.Clone();
    }

    public bool HasOverride(string url)
    {
        lock (sync)
            return data.Sites.ContainsKey(SiteOf(url));
    }

    public void Set(string url, SiteShields shields)
    {
        var site = SiteOf(url);
        if (site.Length == 0)
            return;

        lock (sync)
        {
            data.Sites[site] = shields.Clone();
            Save();
        }

        Changed?.Invoke();
    }

    public void Reset(string url)
    {
        lock (sync)
        {
            if (!data.Sites.Remove(SiteOf(url)))
                return;
            Save();
        }

        Changed?.Invoke();
    }

    public void SetDefault(SiteShields shields)
    {
        lock (sync)
        {
            data.Default = shields.Clone();
            Save();
        }

        Changed?.Invoke();
    }

    public void SetExtraLists(IEnumerable<string> uuids)
    {
        lock (sync)
        {
            data.Lists = new List<string>(uuids);
            Save();
        }

        Changed?.Invoke();
    }

    private void Save()
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            HostLog.Warn($"shields.json not saved: {ex.Message}");
        }
    }
}
