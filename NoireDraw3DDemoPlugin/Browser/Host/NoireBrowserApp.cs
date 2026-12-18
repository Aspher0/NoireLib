using System;
using System.IO;
using System.Threading;
using CefSharp.OffScreen;
using NoireDraw3DDemoPlugin.Browser.Host.Shields;
using NoireLib.BrowserHost;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// The browser built on NoireLib.BrowserHost: its own pages, Brave's shields, bookmarks, history, user scripts.
internal sealed class NoireBrowserApp : BrowserHostApp
{
    private BrowserStore? store;
    private NoireScheme? scheme;
    private BraveShields? shields;
    private AppServices? services;
    private ChromeExtensions? extensions;

    public override void ConfigureCef(CefSettings settings, HostEnvironment environment)
    {
        NoireScheme.DataDirectory = environment.DataDirectory;
        HonourClearCache(environment.DataDirectory);
        store = new BrowserStore(environment.DataDirectory);
        scheme = new NoireScheme(store);
        NoireScheme.Register(settings, scheme);

        // Chrome extensions are read only as Chromium starts: the ones installed are loaded, nothing else Chrome
        // would pick up on its own (what other software registered for Chrome).
        extensions = new ChromeExtensions(Path.Combine(environment.DataDirectory, "extensions"));
        var load = extensions.PrepareForStart();
        if (load.Count > 0)
        {
            var folders = string.Join(",", load);
            settings.CefCommandLineArgs.Remove("disable-extensions");
            settings.CefCommandLineArgs["load-extension"] = folders;
            settings.CefCommandLineArgs["disable-extensions-except"] = folders;
            settings.CefCommandLineArgs["disable-features"] = settings.CefCommandLineArgs["disable-features"] + ",DisableLoadExtensionCommandLineSwitch";
            HostLog.Info($"loading {load.Count} extension(s)");
        }
    }

    public override void Start(HostEnvironment environment)
    {
        environment.Profile.RegisterSchemeHandlerFactory(NoireScheme.Name, string.Empty, scheme);

        var adBlock = new AdBlockService(Path.Combine(environment.DataDirectory, "adblock"));
        adBlock.Start();
        shields = new BraveShields(Path.Combine(environment.DataDirectory, "shields"), environment.Language, new ShieldsSettings(environment.DataDirectory), adBlock);
        shields.Start();
        services = new AppServices(shields, store!, new Downloads(Path.Combine(environment.DataDirectory, "downloads")), new UserScripts(Path.Combine(environment.DataDirectory, "userscripts")), extensions!);
        NoireScheme.Services = services;
        extensions!.CheckUpdates(CefSharp.Cef.ChromiumVersion);
    }

    public override HostSurface CreateSurface(SurfaceSetup setup) => new ChromeSurface(setup, services!);

    // The engine ready, and a few requests it must block, before the screen is drawn.
    public override void PrepareSelfTest(HostEnvironment environment)
    {
        var waited = 0;
        while (shields is { EngineReady: false } && waited < 240)
        {
            Thread.Sleep(1000);
            waited++;
        }

        if (shields == null)
            return;

        HostLog.Info($"shields after {waited} s: {shields.Status}");
        var site = shields.Settings.For("https://www.youtube.com/");
        foreach (var (url, type) in new[]
        {
            ("https://ad.doubleclick.net/ddm/adj/x.js", AdBlockResource.Script),
            ("https://www.youtube.com/s/player/x/base.js", AdBlockResource.Script),
            ("https://www.googletagmanager.com/gtag/js?id=1", AdBlockResource.Script),
            ("https://www.youtube.com/api/stats/ads?x=1", AdBlockResource.XmlHttpRequest),
        })
            HostLog.Info($"check {url}: {(shields.ShouldBlock(url, "https://www.youtube.com/watch?v=x", type, site) ? "BLOCK" : "allow")}");

        var cosmetics = shields.CosmeticsFor("https://www.youtube.com/watch?v=x");
        HostLog.Info($"youtube cosmetics: {cosmetics?.HideSelectors.Count ?? 0} selectors, script {cosmetics?.InjectedScript.Length ?? 0} chars, generichide {cosmetics?.GenericHide}");
    }

    public override void Dispose() => shields?.Dispose();

    // A cache clear asked from the settings page happens here, before CEF opens the profile.
    private static void HonourClearCache(string dataDirectory)
    {
        var marker = Path.Combine(dataDirectory, NoireScheme.ClearCacheMarker);
        if (!File.Exists(marker))
            return;

        try
        {
            foreach (var name in new[] { "Cache", "Code Cache", "GPUCache", "DawnCache", "GrShaderCache", "ShaderCache" })
            {
                var dir = Path.Combine(dataDirectory, "cef", "profile", name);
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }

            File.Delete(marker);
            HostLog.Info("cache cleared");
        }
        catch (Exception ex)
        {
            HostLog.Warn($"cache clear: {ex.Message}");
        }
    }
}
