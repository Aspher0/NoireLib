using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CefSharp;
using CefSharp.OffScreen;
using NoireLib.BrowserHost;
using NoireDraw3DDemoPlugin.Browser.Host.Shields;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// noire:// serves the browser's own pages (chrome, newtab, history, bookmarks, settings, extensions) from embedded
// files, its data as JSON, and noire://api/ mutations for those pages. Actions (noire://action/...) never load:
// the request handler intercepts them.
internal sealed class NoireScheme : ISchemeHandlerFactory
{
    public const string Name = "noire";
    public const string ChromeUrl = "noire://chrome/";
    public const string NewTabUrl = "noire://newtab/";
    public const string HistoryUrl = "noire://history/";
    public const string BookmarksUrl = "noire://bookmarks/";
    public const string SettingsUrl = "noire://settings/";
    public const string ExtensionsUrl = "noire://extensions/";
    public const string UboBuildUrl = "noire://ubo-build/";

    // A marker the next start honours before CEF opens the profile: the cache cannot be deleted while it is in use.
    public const string ClearCacheMarker = "clear-cache";

    // Imports uBO's scriptlet modules and posts the list Brave builds its resources from.
    private const string UboBuildPage = "<!doctype html><html><head><meta charset=\"utf-8\"></head><body><script type=\"module\">"
        + "import { builtinScriptlets } from 'noire://ubo/resources/scriptlets.js';"
        + "const out = builtinScriptlets.map(s => ({ name: s.name, aliases: s.aliases || [], fn: s.fn.toString(), dependencies: s.dependencies || [] }));"
        + "CefSharp.PostMessage(JSON.stringify(out));"
        + "</script></body></html>";

    private readonly BrowserStore store;

    public NoireScheme(BrowserStore store)
    {
        this.store = store;
    }

    // Set once the host has built its services; the api endpoints answer 503 until then.
    public static AppServices? Services { get; set; }

    public static string DataDirectory { get; set; } = string.Empty;

    // The global context's registration, for incognito pages and the scriptlet build. The profile is a context of its
    // own and gets the same factory through RegisterSchemeHandlerFactory.
    public static void Register(CefSettings settings, NoireScheme factory)
    {
        settings.RegisterScheme(new CefCustomScheme
        {
            SchemeName = Name,
            SchemeHandlerFactory = factory,
            IsStandard = true,
            IsSecure = true,
            IsCorsEnabled = true,
            IsFetchEnabled = true,
            IsLocal = false,
            IsDisplayIsolated = false,
        });
    }

    public IResourceHandler Create(IBrowser browser, IFrame frame, string schemeName, IRequest request)
    {
        var uri = new Uri(request.Url);
        switch (uri.Host)
        {
            case "chrome":
                return Page("chrome.html");
            case "newtab":
                return Page("newtab.html");
            case "history":
                return Page("history.html");
            case "bookmarks":
                return Page("bookmarks.html");
            case "settings":
                return Page("settings.html");
            case "extensions":
                return Page("extensions.html");
            case "data":
                return Data(uri);
            case "api":
                return Api(uri);
            case "ubo-build":
                return ResourceHandler.FromString(UboBuildPage, Encoding.UTF8, mimeType: "text/html");
            case "ubo":
            {
                // /resources/<file> is src/js/resources, /<file> is src/js: the modules import both.
                var name = Path.GetFileName(uri.AbsolutePath);
                var inResources = uri.AbsolutePath.StartsWith("/resources/", StringComparison.Ordinal);
                var file = Path.Combine(inResources ? Shields.BraveShields.UboDirectory : Shields.BraveShields.UboParentDirectory, name);
                if (name.Length == 0 || !name.EndsWith(".js", StringComparison.Ordinal) || !File.Exists(file))
                    return ResourceHandler.ForErrorMessage("Not found", System.Net.HttpStatusCode.NotFound);
                return ResourceHandler.FromFilePath(file, "application/javascript");
            }

            default:
                return ResourceHandler.ForErrorMessage("Not found", System.Net.HttpStatusCode.NotFound);
        }
    }

    private static IResourceHandler Page(string file)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var stream = assembly.GetManifestResourceStream($"NoireDraw3DDemoPlugin.Browser.Host.Chrome.{file}");
        if (stream == null)
            return ResourceHandler.ForErrorMessage($"Missing {file}", System.Net.HttpStatusCode.NotFound);

        return ResourceHandler.FromStream(stream, "text/html", autoDisposeStream: true);
    }

    private IResourceHandler Data(Uri uri)
    {
        switch (uri.AbsolutePath.Trim('/'))
        {
            case "bookmarks":
                return Json(JsonSerializer.Serialize(store.Bookmarks));
            case "history":
            {
                var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                int.TryParse(query["limit"], out var limit);
                return Json(JsonSerializer.Serialize(store.History(limit <= 0 ? 500 : limit, query["distinct"] == "1")));
            }

            default:
                return ResourceHandler.ForErrorMessage("Not found", System.Net.HttpStatusCode.NotFound);
        }
    }

    private IResourceHandler Api(Uri uri)
    {
        var services = Services;
        if (services == null)
            return ResourceHandler.ForErrorMessage("Starting", System.Net.HttpStatusCode.ServiceUnavailable);

        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        try
        {
            switch (uri.AbsolutePath.Trim('/'))
            {
                case "state":
                    return Json(State(services));

                case "set":
                {
                    var key = query["key"] ?? string.Empty;
                    if (key.Length == 0)
                        return Bad("key");
                    store.SetSetting(key, query["value"] ?? string.Empty);
                    return Ok();
                }

                case "shields-default":
                {
                    var shields = services.Shields.Settings.Default;
                    if (!Apply(shields, query["key"], query["value"]))
                        return Bad("key");
                    services.Shields.Settings.SetDefault(shields);
                    return Ok();
                }

                case "lists":
                {
                    var uuids = (query["uuids"] ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    services.Shields.Settings.SetExtraLists(uuids);
                    return Ok();
                }

                case "clear":
                    return Clear(services, query["what"]);

                case "userscripts":
                    return Json(JsonSerializer.Serialize(new
                    {
                        dir = services.Scripts.Directory,
                        scripts = services.Scripts.All().Select(s => new { file = s.File, name = s.Name, version = s.Version, description = s.Description, matches = s.Matches.Count, enabled = s.Enabled }),
                    }));

                case "userscript":
                {
                    var file = query["file"] ?? string.Empty;
                    if (file.Length == 0)
                        return Bad("file");
                    services.Scripts.SetEnabled(file, query["enabled"] != "false");
                    return Ok();
                }

                case "chrome-extensions":
                    return Json(JsonSerializer.Serialize(new
                    {
                        dir = services.Extensions.Directory,
                        extensions = services.Extensions.All().Select(e => new
                        {
                            id = e.Id, name = e.Name, version = e.Version, description = e.Description, enabled = e.Enabled,
                            popup = e.Popup == null ? null : ChromeExtensions.PageUrl(e.Id, e.Popup),
                            options = e.Options == null ? null : ChromeExtensions.PageUrl(e.Id, e.Options),
                        }),
                    }));

                case "chrome-extension-icon":
                {
                    var file = services.Extensions.IconFile(query["id"] ?? string.Empty);
                    if (file == null)
                        return Bad("id");
                    var mime = Path.GetExtension(file).ToLowerInvariant() switch
                    {
                        ".svg" => "image/svg+xml",
                        ".jpg" or ".jpeg" => "image/jpeg",
                        ".webp" => "image/webp",
                        ".gif" => "image/gif",
                        _ => "image/png",
                    };
                    return ResourceHandler.FromStream(File.OpenRead(file), mime, autoDisposeStream: true);
                }

                case "chrome-extension-install":
                {
                    var id = ChromeExtensions.IdIn(query["id"] ?? string.Empty);
                    if (id == null)
                        return Bad("id");
                    var job = services.Extensions.Install(id, Cef.ChromiumVersion, installed: name => RestartSoon($"Loading {name}…"));
                    return Json(JsonSerializer.Serialize(new { id, state = job.State }));
                }

                case "chrome-extension-job":
                {
                    var job = services.Extensions.JobFor(query["id"] ?? string.Empty);
                    return Json(JsonSerializer.Serialize(new { state = job?.State ?? "none", name = job?.Name ?? string.Empty, error = job?.Error ?? string.Empty }));
                }

                case "chrome-extension-enable":
                {
                    var enabled = query["enabled"] != "false";
                    if (services.Extensions.SetEnabled(query["id"] ?? string.Empty, enabled) is { } name)
                        RestartSoon(enabled ? $"Loading {name}…" : $"Turning {name} off…");
                    return Ok();
                }

                case "chrome-extension-remove":
                    if (services.Extensions.Remove(query["id"] ?? string.Empty) is { } removed)
                        RestartSoon($"Removing {removed}…");
                    return Ok();

                case "open-userscripts":
                    OpenFolder(services.Scripts.Directory);
                    return Ok();

                default:
                    return ResourceHandler.ForErrorMessage("Not found", System.Net.HttpStatusCode.NotFound);
            }
        }
        catch (Exception ex)
        {
            HostLog.Warn($"api {uri.AbsolutePath}: {ex.Message}");
            return ResourceHandler.ForErrorMessage(ex.Message, System.Net.HttpStatusCode.InternalServerError);
        }
    }

    private string State(AppServices services)
    {
        var shields = services.Shields;
        var d = shields.Settings.Default;
        return JsonSerializer.Serialize(new
        {
            settings = store.AllSettings(),
            searchEngines = BrowserStore.SearchEngines.Select(e => new { key = e.Key, title = e.Title }),
            shieldsDefault = new { adblock = d.AdBlock, scripts = d.BlockScripts, cookies = d.Cookies, https = d.UpgradeHttps },
            extraLists = shields.Settings.ExtraLists,
            catalog = shields.Catalog.Select(c => new { uuid = c.Uuid, title = c.Title, @default = c.Default, langs = c.Langs }),
            language = shields.Language,
            engineReady = shields.EngineReady,
            engineStatus = shields.Status,
            listsLoaded = shields.ListsLoaded,
            historyCount = store.History(int.MaxValue, false).Count,
            userScriptsDir = services.Scripts.Directory,
            chromium = Cef.ChromiumVersion,
        });
    }

    private static bool Apply(Shields.SiteShields shields, string? key, string? value)
    {
        switch (key)
        {
            case "adblock":
                shields.AdBlock = value is "aggressive" or "off" ? value : "standard";
                return true;
            case "scripts":
                shields.BlockScripts = value == "true";
                return true;
            case "cookies":
                shields.Cookies = value is "all" or "none" ? value : "third-party";
                return true;
            case "https":
                shields.UpgradeHttps = value == "true";
                return true;
            default:
                return false;
        }
    }

    private IResourceHandler Clear(AppServices services, string? what)
    {
        switch (what)
        {
            case "history":
                store.ClearHistory();
                return Ok();
            case "cookies":
                Cef.GetGlobalCookieManager().DeleteCookies(string.Empty, string.Empty);
                return Ok();
            case "cache":
                if (DataDirectory.Length > 0)
                    File.WriteAllText(Path.Combine(DataDirectory, ClearCacheMarker), DateTime.UtcNow.ToString("O"));
                return Ok();
            default:
                return Bad("what");
        }
    }

    private static void OpenFolder(string directory)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{directory}\"") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            HostLog.Warn($"open folder: {ex.Message}");
        }
    }

    // After the page that asked had its answer.
    private static void RestartSoon(string message)
        => _ = System.Threading.Tasks.Task.Delay(300).ContinueWith(_ => NoireLib.BrowserHost.BrowserHostRuntime.RequestRestart(message));

    private static IResourceHandler Ok() => Json("{\"ok\":true}");

    private static IResourceHandler Bad(string field) => ResourceHandler.ForErrorMessage($"Missing or invalid {field}", System.Net.HttpStatusCode.BadRequest);

    private static IResourceHandler Json(string json)
    {
        var handler = new ResourceHandler("application/json", new MemoryStream(Encoding.UTF8.GetBytes(json)), autoDisposeStream: true, charset: "utf-8");
        handler.Headers.Add("Cache-Control", "no-store");
        return handler;
    }
}
