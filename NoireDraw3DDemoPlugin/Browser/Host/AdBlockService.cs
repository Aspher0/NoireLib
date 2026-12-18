using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CefSharp;
using NoireLib.BrowserHost;
using NoireDraw3DDemoPlugin.Browser.Host.Shields;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// EasyList, fetched into the data directory and refreshed weekly, with a bundled fallback for the first offline run.
internal sealed class AdBlockService
{
    private const string ListUrl = "https://easylist.to/easylist/easylist.txt";
    private static readonly TimeSpan Refresh = TimeSpan.FromDays(7);

    private readonly string directory;
    private volatile AdBlockFilter filter = AdBlockFilter.Parse(Fallback.Lines);

    public AdBlockService(string directory)
    {
        this.directory = directory;
    }

    public AdBlockFilter Filter => filter;

    public void Start()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, "easylist.txt");
                if (File.Exists(path))
                {
                    filter = AdBlockFilter.Parse(await File.ReadAllLinesAsync(path));
                    HostLog.Info($"adblock: {filter.RuleCount} network rules, {filter.CosmeticCount} cosmetic, {filter.Skipped} skipped (cached list)");
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < Refresh)
                        return;
                }

                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("NoireBrowser/1.0");
                var text = await http.GetStringAsync(ListUrl);
                if (!text.Contains("[Adblock", StringComparison.OrdinalIgnoreCase))
                    return;

                await File.WriteAllTextAsync(path, text);
                filter = AdBlockFilter.Parse(text.Split('\n'));
                HostLog.Info($"adblock: {filter.RuleCount} network rules, {filter.CosmeticCount} cosmetic, {filter.Skipped} skipped (downloaded)");
            }
            catch (Exception ex)
            {
                HostLog.Warn($"adblock list unavailable, bundled rules in use: {ex.Message}");
            }
        });
    }

    public static AdBlockResource Classify(ResourceType type) => type switch
    {
        ResourceType.MainFrame => AdBlockResource.Document,
        ResourceType.SubFrame => AdBlockResource.SubDocument,
        ResourceType.Script => AdBlockResource.Script,
        ResourceType.Stylesheet => AdBlockResource.Stylesheet,
        ResourceType.Image => AdBlockResource.Image,
        ResourceType.FontResource => AdBlockResource.Font,
        ResourceType.Media => AdBlockResource.Media,
        ResourceType.Xhr => AdBlockResource.XmlHttpRequest,
        ResourceType.Ping => AdBlockResource.Ping,
        ResourceType.Object => AdBlockResource.Object,
        _ => AdBlockResource.Other,
    };

    // The cosmetic rules for a page, as one stylesheet appended to its head.
    public string CosmeticScript(string documentUrl)
    {
        var selectors = filter.CosmeticSelectors(documentUrl);
        if (selectors.Count == 0)
            return string.Empty;

        var css = string.Join(",\n", selectors) + " { display: none !important; }";
        css = css.Replace("\\", "\\\\").Replace("`", "\\`").Replace("${", "\\${");
        return "(()=>{const s=document.getElementById('noire-adblock')??document.createElement('style');s.id='noire-adblock';s.textContent=`" + css + "`;(document.head||document.documentElement).append(s);})();";
    }

    // A first list so blocking works before the download lands, and offline.
    private static class Fallback
    {
        public static readonly string[] Lines =
        [
            "||doubleclick.net^",
            "||googlesyndication.com^",
            "||googleadservices.com^",
            "||adservice.google.com^",
            "||pagead2.googlesyndication.com^",
            "||adnxs.com^",
            "||adsrvr.org^",
            "||rubiconproject.com^",
            "||pubmatic.com^",
            "||openx.net^",
            "||criteo.com^",
            "||criteo.net^",
            "||taboola.com^",
            "||outbrain.com^",
            "||amazon-adsystem.com^",
            "||scorecardresearch.com^",
            "||quantserve.com^",
            "||moatads.com^",
            "||adsafeprotected.com^",
            "||doubleverify.com^",
            "||casalemedia.com^",
            "||indexww.com^",
            "||smartadserver.com^",
            "||teads.tv^",
            "||yieldmo.com^",
            "||sharethrough.com^",
            "||media.net^",
            "||33across.com^",
            "||bidswitch.net^",
            "||serving-sys.com^",
            "||zedo.com^",
            "||advertising.com^",
            "||adform.net^",
            "||exoclick.com^",
            "||popads.net^",
            "||propellerads.com^",
            "||hotjar.com^$third-party",
            "||google-analytics.com^$third-party",
            "||googletagmanager.com/gtag/js$third-party",
            "/pagead/$third-party",
            "/adsbygoogle.$script",
            "##.adsbygoogle",
            "##ins.adsbygoogle",
            "##[id^=\"google_ads_\"]",
            "##[id^=\"div-gpt-ad\"]",
            "##.ad-container",
            "##.ad-banner",
            "##.advertisement",
            "##.ytd-display-ad-renderer",
            "##ytd-ad-slot-renderer",
            "##.ytp-ad-overlay-container",
            "##ytd-promoted-sparkles-web-renderer",
            "##ytd-in-feed-ad-layout-renderer",
            "##.ytd-banner-promo-renderer",
            "##ytd-merch-shelf-renderer",
            "youtube.com##ytd-rich-item-renderer:has(ytd-ad-slot-renderer)",
        ];
    }
}
