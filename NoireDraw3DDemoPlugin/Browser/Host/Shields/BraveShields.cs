using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CefSharp;
using CefSharp.OffScreen;
using NoireLib.BrowserHost;

namespace NoireDraw3DDemoPlugin.Browser.Host.Shields;

// Brave's blocking, assembled the way Brave assembles it: its list catalog (defaults, the user's language, the
// user's picks), its resources plus uBlock Origin's scriptlets and redirect resources, all fed to adblock-rust.
// The built engine is cached on disk and restored at once on the next start; lists refresh in the background and
// the engine is swapped when the new one is ready. Without the native library, EasyList in C# stands in.
internal sealed class BraveShields : IDisposable
{
    private const string CatalogUrl = "https://raw.githubusercontent.com/brave/adblock-resources/master/filter_lists/list_catalog.json";
    private const string BraveResourcesUrl = "https://raw.githubusercontent.com/brave/adblock-resources/master/dist/resources.json";
    private const string UboTreeApi = "https://api.github.com/repos/gorhill/uBlock/contents/src/js/resources";
    private const string UboRaw = "https://raw.githubusercontent.com/gorhill/uBlock/master/";
    private const string UboWarApi = "https://api.github.com/repos/gorhill/uBlock/contents/src/web_accessible_resources";
    private static readonly TimeSpan ListRefresh = TimeSpan.FromHours(12);
    private static readonly TimeSpan ResourceRefresh = TimeSpan.FromDays(7);

    private readonly string directory;
    private readonly string language;
    private readonly ShieldsSettings settings;
    private readonly AdBlockService fallback;
    // As in Brave: the lists marked first_party_protections make the default engine, checked on every request; the
    // others make the additional engine, checked on third-party requests only unless the site is set to aggressive.
    private readonly object engineSync = new();
    private NativeAdblock.Engine? engine;
    private NativeAdblock.Engine? additional;
    private string? resourcesJson;
    private volatile bool refreshing;
    private bool disposed;

    public BraveShields(string directory, string language, ShieldsSettings settings, AdBlockService fallback)
    {
        this.directory = directory;
        this.language = language;
        this.settings = settings;
        this.fallback = fallback;
        Directory.CreateDirectory(directory);
        UboDirectory = Path.Combine(directory, "ubo", "resources");
        UboParentDirectory = Path.Combine(directory, "ubo");
        settings.Changed += () => _ = Task.Run(() => Refresh(force: true));
    }

    public static string UboDirectory { get; private set; } = string.Empty;

    public static string UboParentDirectory { get; private set; } = string.Empty;

    public ShieldsSettings Settings => settings;

    // Two-letter interface language; the catalog's language lists for it are always on.
    public string Language => language.Length >= 2 ? language[..2].ToLowerInvariant() : "en";

    public bool NativeAvailable { get; private set; }

    public bool EngineReady
    {
        get
        {
            lock (engineSync)
                return engine != null;
        }
    }

    public string Status { get; private set; } = "starting";

    public int ListsLoaded { get; private set; }

    public DateTime BuiltAt { get; private set; }

    public void Start()
    {
        NativeAvailable = NativeAdblock.IsAvailable;
        if (!NativeAvailable)
        {
            Status = "native engine missing, EasyList fallback";
            HostLog.Warn("noire_adblock.dll not loadable: Brave's engine is off, the C# EasyList matcher stands in");
            return;
        }

        HostLog.Info($"shields: {NativeAdblock.Version()}");
        _ = Task.Run(() =>
        {
            RestoreCached();
            Refresh(force: false);
        });
    }

    private void RestoreCached()
    {
        try
        {
            var path = Path.Combine(directory, "engine.bin");
            var additionalPath = Path.Combine(directory, "engine-additional.bin");
            var resources = Path.Combine(directory, "resources.json");
            var catalogPath = Path.Combine(directory, "catalog.json");
            if (File.Exists(catalogPath))
                ReadCatalog(File.ReadAllText(catalogPath));
            if (!File.Exists(path))
                return;

            var bytes = File.ReadAllBytes(path);
            var restored = NativeAdblock.Engine.Restore(bytes);
            if (restored == null)
            {
                HostLog.Warn("shields: cached engine unreadable, rebuilding");
                return;
            }

            NativeAdblock.Engine? restoredAdditional = null;
            if (File.Exists(additionalPath))
                restoredAdditional = NativeAdblock.Engine.Restore(File.ReadAllBytes(additionalPath));

            if (File.Exists(resources))
            {
                resourcesJson = File.ReadAllText(resources);
                restored.UseResources(resourcesJson);
                restoredAdditional?.UseResources(resourcesJson);
            }

            Swap(restored, restoredAdditional);
            BuiltAt = File.GetLastWriteTimeUtc(path);
            Status = "ready (cached)";
            HostLog.Info($"shields: engines restored from cache ({bytes.Length / 1024} KB)");
        }
        catch (Exception ex)
        {
            HostLog.Warn($"shields: cache restore failed: {ex.Message}");
        }
    }

    private void Swap(NativeAdblock.Engine? next, NativeAdblock.Engine? nextAdditional)
    {
        NativeAdblock.Engine? old, oldAdditional;
        lock (engineSync)
        {
            old = engine;
            oldAdditional = additional;
            engine = next;
            additional = nextAdditional;
        }

        old?.Dispose();
        oldAdditional?.Dispose();
    }

    // Lists older than the refresh interval, or a changed selection, rebuild the engine in the background.
    public void Refresh(bool force)
    {
        if (!NativeAvailable || disposed || refreshing)
            return;

        refreshing = true;
        try
        {
            var stamp = Path.Combine(directory, "engine.bin");
            var fresh = File.Exists(stamp) && DateTime.UtcNow - File.GetLastWriteTimeUtc(stamp) < ListRefresh;
            if (fresh && !force && EngineReady)
                return;

            Status = "updating lists";
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NoireBrowser/1.0 (+https://github.com/Aspher0)");

            var lists = DownloadLists(http, out var count, out var additionalLists);
            var resources = EnsureResources(http);
            Status = "building engine";
            var started = DateTime.UtcNow;
            var built = NativeAdblock.Engine.Build(lists, resources);
            var builtAdditional = additionalLists.Count > 0 ? NativeAdblock.Engine.Build(additionalLists, resources) : null;
            Swap(built, builtAdditional);
            resourcesJson = resources;
            ListsLoaded = count;
            BuiltAt = DateTime.UtcNow;
            File.WriteAllBytes(stamp, built.Serialize());
            var additionalPath = Path.Combine(directory, "engine-additional.bin");
            if (builtAdditional != null)
                File.WriteAllBytes(additionalPath, builtAdditional.Serialize());
            else if (File.Exists(additionalPath))
                File.Delete(additionalPath);
            Status = "ready";
            HostLog.Info($"shields: engines built from {count} lists in {(DateTime.UtcNow - started).TotalSeconds:0.0} s");
        }
        catch (Exception ex)
        {
            Status = EngineReady ? "ready (update failed)" : "update failed, EasyList fallback";
            HostLog.Warn($"shields: refresh failed: {ex.Message}");
        }
        finally
        {
            refreshing = false;
        }
    }

    private sealed class CatalogEntry
    {
        public string uuid { get; set; } = string.Empty;
        public string title { get; set; } = string.Empty;
        public bool? default_enabled { get; set; }
        public List<string>? langs { get; set; }
        public List<string>? platforms { get; set; }
        public List<Source>? sources { get; set; }
        public bool? first_party_protections { get; set; }
    }

    private sealed class Source
    {
        public string url { get; set; } = string.Empty;
        public string? format { get; set; }
    }

    // The catalog's default lists, the ones for the interface language, and the user's extra picks; those with
    // first-party protections feed the default engine, the rest the additional one.
    private List<string> DownloadLists(HttpClient http, out int count, out List<string> additionalTexts)
    {
        additionalTexts = new List<string>();
        var catalogPath = Path.Combine(directory, "catalog.json");
        string catalogText;
        try
        {
            catalogText = http.GetStringAsync(CatalogUrl).GetAwaiter().GetResult();
            File.WriteAllText(catalogPath, catalogText);
        }
        catch (Exception) when (File.Exists(catalogPath))
        {
            catalogText = File.ReadAllText(catalogPath);
        }

        var catalog = ReadCatalog(catalogText);
        var extra = new HashSet<string>(settings.ExtraLists, StringComparer.OrdinalIgnoreCase);
        var lang = Language;
        var wanted = catalog.Where(e => IsDefault(e) || (e.langs != null && e.langs.Contains(lang)) || extra.Contains(e.uuid)).ToList();

        var listsDir = Path.Combine(directory, "lists");
        Directory.CreateDirectory(listsDir);
        var texts = new List<string>();
        count = 0;
        foreach (var entry in wanted)
        {
            var builder = new StringBuilder();
            foreach (var source in entry.sources ?? new List<Source>())
            {
                if (string.IsNullOrEmpty(source.url) || (source.format != null && source.format != "Standard"))
                    continue;

                var file = Path.Combine(listsDir, Hash(source.url) + ".txt");
                string text;
                try
                {
                    text = http.GetStringAsync(source.url).GetAwaiter().GetResult();
                    File.WriteAllText(file, text);
                }
                catch (Exception ex)
                {
                    if (!File.Exists(file))
                    {
                        HostLog.Warn($"shields: list unavailable {source.url}: {ex.Message}");
                        continue;
                    }

                    text = File.ReadAllText(file);
                }

                builder.Append(text).Append('\n');
                count++;
            }

            if (builder.Length > 0)
            {
                if (entry.first_party_protections == true)
                    texts.Add(builder.ToString());
                else
                    additionalTexts.Add(builder.ToString());
            }
        }

        return texts;
    }

    // Brave's default set: lists on by default and not restricted to a platform.
    private static bool IsDefault(CatalogEntry e) => e.default_enabled == true && (e.platforms == null || e.platforms.Count == 0);

    private List<CatalogEntry> ReadCatalog(string text)
    {
        List<CatalogEntry> catalog;
        try
        {
            catalog = JsonSerializer.Deserialize<List<CatalogEntry>>(text) ?? new List<CatalogEntry>();
        }
        catch (JsonException ex)
        {
            HostLog.Warn($"shields: catalog unreadable: {ex.Message}");
            catalog = new List<CatalogEntry>();
        }

        Catalog = catalog.Select(e => (e.uuid, e.title, IsDefault(e), e.langs ?? new List<string>())).ToList();
        return catalog;
    }

    public List<(string Uuid, string Title, bool Default, List<string> Langs)> Catalog { get; private set; } = new();

    private static string Hash(string text)
    {
        var bytes = System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    // Brave's resources.json, uBO's scriptlets (compiled from their source through V8) and redirect resources.
    private string EnsureResources(HttpClient http)
    {
        var path = Path.Combine(directory, "resources.json");
        if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < ResourceRefresh)
            return File.ReadAllText(path);

        Status = "updating resources";
        var all = new List<JsonElement>();
        try
        {
            var brave = http.GetStringAsync(BraveResourcesUrl).GetAwaiter().GetResult();
            all.AddRange(JsonDocument.Parse(brave).RootElement.EnumerateArray().Select(e => e.Clone()));
        }
        catch (Exception ex)
        {
            HostLog.Warn($"shields: brave resources unavailable: {ex.Message}");
        }

        try
        {
            all.AddRange(RedirectResources(http));
        }
        catch (Exception ex)
        {
            HostLog.Warn($"shields: uBO redirect resources unavailable: {ex.Message}");
        }

        try
        {
            all.AddRange(Scriptlets(http));
        }
        catch (Exception ex)
        {
            HostLog.Warn($"shields: uBO scriptlets unavailable: {ex.Message}");
        }

        var json = JsonSerializer.Serialize(all);
        if (all.Count > 0)
            File.WriteAllText(path, json);
        HostLog.Info($"shields: {all.Count} resources");
        return json;
    }

    private sealed class GitHubFile
    {
        public string name { get; set; } = string.Empty;
        public string? download_url { get; set; }
        public string type { get; set; } = string.Empty;
    }

    // uBO's web accessible resources, each a resource named by its file, with the aliases redirect-resources.js gives it.
    private IEnumerable<JsonElement> RedirectResources(HttpClient http)
    {
        var mapText = http.GetStringAsync(UboRaw + "src/js/redirect-resources.js").GetAwaiter().GetResult();
        var aliases = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(mapText, @"\[\s*'([^']+)'\s*,\s*\{([^}]*)\}", RegexOptions.Singleline))
        {
            var name = m.Groups[1].Value;
            var alias = Regex.Match(m.Groups[2].Value, @"alias:\s*(\[[^\]]*\]|'[^']*')");
            if (!alias.Success)
                continue;

            var list = Regex.Matches(alias.Groups[1].Value, @"'([^']+)'").Select(a => a.Groups[1].Value).ToList();
            aliases[name] = list;
        }

        var files = JsonSerializer.Deserialize<List<GitHubFile>>(http.GetStringAsync(UboWarApi).GetAwaiter().GetResult()) ?? new List<GitHubFile>();
        var dir = Path.Combine(directory, "ubo-war");
        Directory.CreateDirectory(dir);
        foreach (var file in files.Where(f => f.type == "file" && f.download_url != null && f.name != "README.txt" && f.name != "google-ima-dai.js"))
        {
            var local = Path.Combine(dir, file.name);
            byte[] bytes;
            try
            {
                bytes = http.GetByteArrayAsync(file.download_url!).GetAwaiter().GetResult();
                File.WriteAllBytes(local, bytes);
            }
            catch (Exception) when (File.Exists(local))
            {
                bytes = File.ReadAllBytes(local);
            }

            var resource = new Dictionary<string, object>
            {
                ["name"] = file.name,
                ["aliases"] = aliases.TryGetValue(file.name, out var a) ? a : new List<string>(),
                ["kind"] = new Dictionary<string, string> { ["mime"] = Mime(file.name) },
                ["content"] = Convert.ToBase64String(bytes),
            };
            yield return JsonSerializer.SerializeToElement(resource);
        }
    }

    private static string Mime(string name)
    {
        var ext = Path.GetExtension(name).ToLowerInvariant();
        return ext switch
        {
            ".js" => "application/javascript",
            ".html" => "text/html",
            ".css" => "text/css",
            ".json" => "application/json",
            ".xml" => "text/xml",
            ".txt" or "" => "text/plain",
            ".gif" => "image/gif",
            ".png" => "image/png",
            ".mp3" => "audio/mp3",
            ".mp4" => "video/mp4",
            _ => "application/octet-stream",
        };
    }

    // uBO's scriptlets are ES modules exporting functions: V8 turns them into the {name, fn source} list Brave uses.
    private IEnumerable<JsonElement> Scriptlets(HttpClient http)
    {
        var files = JsonSerializer.Deserialize<List<GitHubFile>>(http.GetStringAsync(UboTreeApi).GetAwaiter().GetResult()) ?? new List<GitHubFile>();
        Directory.CreateDirectory(UboDirectory);
        var parents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files.Where(f => f.type == "file" && f.name.EndsWith(".js", StringComparison.Ordinal) && f.download_url != null))
        {
            var local = Path.Combine(UboDirectory, file.name);
            try
            {
                var text = http.GetStringAsync(file.download_url!).GetAwaiter().GetResult();
                File.WriteAllText(local, text);
                foreach (Match m in Regex.Matches(text, @"from\s+'\.\./([\w.-]+\.js)'"))
                    parents.Add(m.Groups[1].Value);
            }
            catch (Exception) when (File.Exists(local))
            {
            }
        }

        // The modules reach up into src/js for a few helpers.
        foreach (var name in parents)
        {
            var local = Path.Combine(UboParentDirectory, name);
            try
            {
                File.WriteAllText(local, http.GetStringAsync(UboRaw + "src/js/" + name).GetAwaiter().GetResult());
            }
            catch (Exception) when (File.Exists(local))
            {
            }
        }

        var json = EvaluateScriptlets();
        if (json == null)
            yield break;

        foreach (var s in JsonDocument.Parse(json).RootElement.EnumerateArray())
        {
            var resource = new Dictionary<string, object>
            {
                ["name"] = s.GetProperty("name").GetString() ?? string.Empty,
                ["aliases"] = s.TryGetProperty("aliases", out var al) ? al.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToList() : new List<string>(),
                ["kind"] = new Dictionary<string, string> { ["mime"] = "application/javascript" },
                ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(s.GetProperty("fn").GetString() ?? string.Empty)),
                ["dependencies"] = s.TryGetProperty("dependencies", out var d) ? d.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToList() : new List<string>(),
            };
            yield return JsonSerializer.SerializeToElement(resource);
        }
    }

    // A hidden browser imports the module set from noire://ubo/ and posts the list back.
    private static string? EvaluateScriptlets()
    {
        if (Cef.IsInitialized != true)
            return null;

        var done = new ManualResetEventSlim(false);
        string? result = null;
        using var browser = new ChromiumWebBrowser(NoireScheme.UboBuildUrl, automaticallyCreateBrowser: false);
        browser.JavascriptMessageReceived += (_, e) =>
        {
            result = e.Message?.ToString();
            done.Set();
        };
        browser.ConsoleMessage += (_, e) => HostLog.Warn($"scriptlet build: {e.Message}");
        using (var window = new WindowInfo { Width = 64, Height = 64 })
        using (var settings = new BrowserSettings { WindowlessFrameRate = 1 })
        {
            window.SetAsWindowless(IntPtr.Zero);
            browser.CreateBrowser(window, settings);
        }

        if (!done.Wait(TimeSpan.FromSeconds(30)))
        {
            HostLog.Warn("scriptlet build: no answer in 30 s");
            return null;
        }

        HostLog.Info($"scriptlet build: {result?.Length ?? 0} bytes");
        return result;
    }

    // ---- queries

    private static readonly Dictionary<AdBlockResource, string> TypeNames = new()
    {
        [AdBlockResource.Document] = "main_frame",
        [AdBlockResource.SubDocument] = "sub_frame",
        [AdBlockResource.Script] = "script",
        [AdBlockResource.Stylesheet] = "stylesheet",
        [AdBlockResource.Image] = "image",
        [AdBlockResource.Font] = "font",
        [AdBlockResource.Media] = "media",
        [AdBlockResource.XmlHttpRequest] = "xmlhttprequest",
        [AdBlockResource.WebSocket] = "websocket",
        [AdBlockResource.Ping] = "ping",
        [AdBlockResource.Object] = "object",
        [AdBlockResource.Other] = "other",
    };

    // True to block, per the site's shields. Standard mode spares first-party matches unless the rule is important.
    public bool ShouldBlock(string url, string documentUrl, AdBlockResource type, SiteShields site)
    {
        if (!site.Enabled || site.AdBlock == "off")
            return false;

        NativeAdblock.Engine? current, more;
        lock (engineSync)
        {
            current = engine;
            more = additional;
        }

        if (current == null)
            return fallback.Filter.ShouldBlock(url, documentUrl, type);

        if (current.ShouldBlock(url, documentUrl, TypeNames[type], out _))
            return true;

        if (more == null)
            return false;

        var thirdParty = ShieldsSettings.SiteOf(url) != ShieldsSettings.SiteOf(documentUrl);
        return (site.AdBlock == "aggressive" || thirdParty) && more.ShouldBlock(url, documentUrl, TypeNames[type], out _);
    }

    public sealed class Cosmetics
    {
        public List<string> HideSelectors = new();
        public List<string> Exceptions = new();
        public string InjectedScript = string.Empty;
        public bool GenericHide;
    }

    public Cosmetics? CosmeticsFor(string url)
    {
        NativeAdblock.Engine? current, more;
        lock (engineSync)
        {
            current = engine;
            more = additional;
        }

        if (current == null)
        {
            var selectors = fallback.Filter.CosmeticSelectors(url);
            return selectors.Count == 0 ? null : new Cosmetics { HideSelectors = new List<string>(selectors) };
        }

        var result = new Cosmetics();
        Merge(result, current.Cosmetic(url));
        if (more != null)
            Merge(result, more.Cosmetic(url));
        return result.HideSelectors.Count == 0 && result.InjectedScript.Length == 0 && !result.GenericHide ? null : result;
    }

    private static void Merge(Cosmetics into, string json)
    {
        if (json.Length == 0)
            return;

        var root = JsonDocument.Parse(json).RootElement;
        if (root.TryGetProperty("injected_script", out var s) && s.GetString() is { Length: > 0 } script)
            into.InjectedScript += script + "\n";
        if (root.TryGetProperty("generichide", out var g) && g.GetBoolean())
            into.GenericHide = true;
        if (root.TryGetProperty("hide_selectors", out var hide))
        {
            foreach (var x in hide.EnumerateArray())
            {
                var v = x.GetString() ?? string.Empty;
                if (!into.HideSelectors.Contains(v))
                    into.HideSelectors.Add(v);
            }
        }

        if (root.TryGetProperty("exceptions", out var ex))
        {
            foreach (var x in ex.EnumerateArray())
            {
                var v = x.GetString() ?? string.Empty;
                if (!into.Exceptions.Contains(v))
                    into.Exceptions.Add(v);
            }
        }
    }

    public List<string> ClassIdSelectors(List<string> classes, List<string> ids, List<string> exceptions)
    {
        NativeAdblock.Engine? current, more;
        lock (engineSync)
        {
            current = engine;
            more = additional;
        }

        var result = new List<string>();
        foreach (var e in new[] { current, more })
        {
            if (e == null)
                continue;

            var json = e.ClassIdSelectors(JsonSerializer.Serialize(classes), JsonSerializer.Serialize(ids), JsonSerializer.Serialize(exceptions));
            if (json.Length == 0)
                continue;

            foreach (var selector in JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>())
            {
                if (!result.Contains(selector))
                    result.Add(selector);
            }
        }

        return result;
    }

    public void Dispose()
    {
        disposed = true;
        Swap(null, null);
    }
}
