using System;
using System.Collections.Generic;
using System.Text.Json;
using CefSharp;
using NoireDraw3DDemoPlugin.Browser.Host.Shields;
using NoireLib.BrowserHost;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// One tab: a page of the surface with the shields on its requests, downloads and find in page.
internal sealed class Tab : IDisposable
{
    private readonly ShieldsRequestHandler requestHandler;
    private readonly BraveShields shields;
    private readonly AppServices services;

    public Tab(ChromeSurface owner, string url, SurfaceRenderer.Region region, AppServices services, Func<string, bool> onAction, Func<string, string> extraHead)
    {
        shields = services.Shields;
        this.services = services;
        Page = new PageView(owner, url, region);
        requestHandler = new ShieldsRequestHandler(shields, onAction) { ExtraHead = extraHead };
        requestHandler.CountsChanged += () => CountsChanged?.Invoke();
        Page.Browser.RequestHandler = requestHandler;
        Page.Browser.DownloadHandler = services.Downloads;
        Page.Browser.FindHandler = new FindResults(this);
        Page.Message += OnPageMessage;
        Page.Browser.LoadError += (_, e) =>
        {
            // An https upgrade that did not connect goes back to http for the host.
            if (e.Frame.IsMain && e.FailedUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && e.ErrorCode is CefErrorCode.ConnectionRefused or CefErrorCode.ConnectionFailed or CefErrorCode.SslProtocolError or CefErrorCode.ConnectionTimedOut or CefErrorCode.NameNotResolved or CefErrorCode.CertCommonNameInvalid or CefErrorCode.CertAuthorityInvalid)
            {
                requestHandler.HttpsFailed(e.FailedUrl);
                Page.Browser.Load("http://" + e.FailedUrl["https://".Length..]);
            }
        };
    }

    public PageView Page { get; }

    public ShieldsRequestHandler Shields => requestHandler;

    public string Url => Page.Url;

    public string Title => Page.Title;

    public bool IsLoading => Page.IsLoading;

    public event Action? CountsChanged;

    public event Action<int, int>? FindResult;

    // The page sends its classes and ids once the DOM exists; the generic cosmetic rules that apply come back as a stylesheet.
    private void OnPageMessage(IDictionary<string, object> message, IFrame frame)
    {
        if (message["type"] as string == "noire-extension")
        {
            OnExtensionMessage(message);
            return;
        }

        if (message["type"] as string != "noire-classes")
            return;

        var selectors = shields.ClassIdSelectors(Strings(message, "classes"), Strings(message, "ids"), Strings(message, "exceptions"));
        if (selectors.Count == 0)
            return;

        var css = JsonSerializer.Serialize(string.Join(",\n", selectors) + "{display:none!important}");
        frame.ExecuteJavaScriptAsync("(()=>{const s=document.createElement('style');s.id='noire-shields-generic';s.textContent=" + css + ";(document.head||document.documentElement).append(s);})();");
    }

    // The Web Store button asks for an extension's state, or for it to be installed.
    private void OnExtensionMessage(IDictionary<string, object> message)
    {
        var id = ChromeExtensions.IdIn(message.TryGetValue("id", out var raw) ? raw as string ?? string.Empty : string.Empty);
        if (id == null)
            return;

        if (message.TryGetValue("action", out var action) && action as string == "install")
        {
            var job = services.Extensions.Install(id, Cef.ChromiumVersion, installed: name => BrowserHostRuntime.RequestRestart($"Loading {name}…"));
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                for (var i = 0; i < 600 && job.State == "downloading"; i++)
                    await System.Threading.Tasks.Task.Delay(100);

                if (job.State == "failed")
                    StoreState(job.State, job.Error);
            });
            return;
        }

        var entry = services.Extensions.All().Find(e => e.Id == id);
        StoreState(entry == null ? "none" : entry.Enabled ? "installed" : "disabled", string.Empty);
    }

    private void StoreState(string state, string detail)
        => Page.Script("window.__noireStore && window.__noireStore.show(" + JsonSerializer.Serialize(state) + "," + JsonSerializer.Serialize(detail) + ");");

    private static List<string> Strings(IDictionary<string, object> message, string key)
    {
        var list = new List<string>();
        if (message.TryGetValue(key, out var value) && value is IList<object> items)
        {
            foreach (var item in items)
            {
                if (item is string s)
                    list.Add(s);
            }
        }

        return list;
    }

    public void Find(string text, bool forward, bool matchCase)
    {
        if (!Page.Initialized)
            return;

        if (string.IsNullOrEmpty(text))
            Page.Browser.StopFinding(true);
        else
            Page.Browser.Find(text, forward, matchCase, findNext: true);
    }

    public void StopFind()
    {
        if (Page.Initialized)
            Page.Browser.StopFinding(true);
    }

    public void Dispose() => Page.Dispose();

    private sealed class FindResults : IFindHandler
    {
        private readonly Tab tab;

        public FindResults(Tab tab)
        {
            this.tab = tab;
        }

        public void OnFindResult(IWebBrowser chromiumWebBrowser, IBrowser browser, int identifier, int count, CefSharp.Structs.Rect selectionRect, int activeMatchOrdinal, bool finalUpdate)
            => tab.FindResult?.Invoke(count, activeMatchOrdinal);
    }
}
