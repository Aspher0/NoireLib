using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using CefSharp;
using CefSharp.Handler;
using NoireLib.BrowserHost;

namespace NoireDraw3DDemoPlugin.Browser.Host.Shields;

// One tab's view of the shields: every request, cookie and document goes through here.
internal sealed class ShieldsRequestHandler : PageRequestHandler
{
    private readonly BraveShields shields;
    private readonly Func<string, bool> onAction;
    private readonly ShieldsResourceHandler resourceHandler;
    private readonly HashSet<string> httpsFailed = new(StringComparer.OrdinalIgnoreCase);

    public ShieldsRequestHandler(BraveShields shields, Func<string, bool> onAction)
    {
        this.shields = shields;
        this.onAction = onAction;
        resourceHandler = new ShieldsResourceHandler(this, shields);
    }

    public bool Enabled { get; set; } = true;

    // More for the head of every document, by the document's URL: the user scripts.
    public Func<string, string>? ExtraHead { get; set; }

    // Per tab, for the shields panel.
    public int BlockedAds;
    public int BlockedScripts;
    public int BlockedCookies;

    public event Action? CountsChanged;

    internal void Counted() => CountsChanged?.Invoke();

    // Actions do things instead of loading; plain http gets upgraded once, and left alone when https failed.
    protected override bool OnBeforeBrowse(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IRequest request, bool userGesture, bool isRedirect)
    {
        if (onAction(request.Url))
            return true;

        if (!Enabled || !frame.IsMain || !request.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return false;

        var site = shields.Settings.For(request.Url);
        var host = AdBlockFilter.HostOfUrl(request.Url);
        if (!site.Enabled || !site.UpgradeHttps || host.Length == 0 || host == "localhost" || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || httpsFailed.Contains(host))
            return false;

        chromiumWebBrowser.Load("https://" + request.Url["http://".Length..]);
        return true;
    }

    // The upgrade did not take: back to http for this host, this session.
    internal void HttpsFailed(string url)
    {
        var host = AdBlockFilter.HostOfUrl(url);
        if (host.Length > 0)
            httpsFailed.Add(host);
    }

    protected override IResourceRequestHandler? GetResourceRequestHandler(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IRequest request, bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
        => resourceHandler;
}

internal sealed class ShieldsResourceHandler : ResourceRequestHandler
{
    private readonly ShieldsRequestHandler owner;
    private readonly BraveShields shields;

    public ShieldsResourceHandler(ShieldsRequestHandler owner, BraveShields shields)
    {
        this.owner = owner;
        this.shields = shields;
        cookieFilter = new CookieFilter(this);
    }

    private static string DocumentOf(IFrame? frame, IRequest request)
    {
        var url = frame?.Url;
        if (!string.IsNullOrEmpty(url) && !url.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            return url;
        return request.ReferrerUrl ?? string.Empty;
    }

    protected override CefReturnValue OnBeforeResourceLoad(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IRequest request, IRequestCallback callback)
    {
        if (!owner.Enabled)
            return CefReturnValue.Continue;

        var kind = AdBlockService.Classify(request.ResourceType);
        var documentUrl = kind == AdBlockResource.Document ? request.Url : DocumentOf(frame, request);
        var site = shields.Settings.For(documentUrl);
        if (!site.Enabled)
            return CefReturnValue.Continue;

        if (site.BlockScripts && kind == AdBlockResource.Script)
        {
            Interlocked.Increment(ref owner.BlockedScripts);
            owner.Counted();
            return CefReturnValue.Cancel;
        }

        if (kind != AdBlockResource.Document && shields.ShouldBlock(request.Url, documentUrl, kind, site))
        {
            Interlocked.Increment(ref owner.BlockedAds);
            owner.Counted();
            return CefReturnValue.Cancel;
        }

        return CefReturnValue.Continue;
    }

    protected override ICookieAccessFilter? GetCookieAccessFilter(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IRequest request)
        => owner.Enabled ? cookieFilter : null;

    private readonly CookieFilter cookieFilter;

    private sealed class CookieFilter : ICookieAccessFilter
    {
        private readonly ShieldsResourceHandler owner;

        public CookieFilter(ShieldsResourceHandler owner)
        {
            this.owner = owner;
        }

        public bool CanSendCookie(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IRequest request, Cookie cookie)
            => owner.CookieAllowed(frame, request);

        public bool CanSaveCookie(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IRequest request, IResponse response, Cookie cookie)
            => owner.CookieAllowed(frame, request);

        public void Dispose()
        {
        }
    }

    private bool CookieAllowed(IFrame? frame, IRequest request)
    {
        if (!owner.Enabled)
            return true;

        var documentUrl = request.ResourceType == ResourceType.MainFrame ? request.Url : DocumentOf(frame, request);
        var site = shields.Settings.For(documentUrl);
        if (!site.Enabled || site.Cookies == "all")
            return true;

        if (site.Cookies == "none")
        {
            Interlocked.Increment(ref owner.BlockedCookies);
            return false;
        }

        var firstParty = ShieldsSettings.SiteOf(request.Url) == ShieldsSettings.SiteOf(documentUrl);
        if (!firstParty)
            Interlocked.Increment(ref owner.BlockedCookies);
        return firstParty;
    }

    // Documents get the site's scriptlets before their own scripts, its hidden selectors, and a script-free policy
    // when scripts are blocked. Only HTML, only pages of ours or the web: noire:// is left alone.
    protected override IResponseFilter? GetResourceResponseFilter(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IRequest request, IResponse response)
    {
        if (request.Url.StartsWith("noire://", StringComparison.OrdinalIgnoreCase))
            return null;

        if (request.ResourceType != ResourceType.MainFrame && request.ResourceType != ResourceType.SubFrame)
            return null;

        var mime = response.MimeType ?? string.Empty;
        if (!mime.Contains("html", StringComparison.OrdinalIgnoreCase))
            return null;

        var site = shields.Settings.For(request.Url);
        var head = new StringBuilder();

        // A page whose policy names a nonce runs only the scripts carrying it ('strict-dynamic' drops 'unsafe-inline'):
        // ours carry the page's own.
        var nonce = NonceOf(response);
        var open = nonce.Length > 0 ? "<script nonce=\"" + nonce + "\">" : "<script>";
        if (request.ResourceType == ResourceType.MainFrame && owner.ExtraHead != null)
        {
            var extra = owner.ExtraHead(request.Url);
            if (extra.Length > 0)
                head.Append(open).Append(extra).Append("</script>");
        }

        if (owner.Enabled && site.Enabled && site.AdBlock != "off")
        {
            var cosmetics = shields.CosmeticsFor(request.Url);
            if (cosmetics != null)
            {
                if (cosmetics.InjectedScript.Length > 0)
                    head.Append(open).Append(cosmetics.InjectedScript).Append("</script>");
                if (cosmetics.HideSelectors.Count > 0)
                    head.Append(nonce.Length > 0 ? "<style id=\"noire-shields\" nonce=\"" + nonce + "\">" : "<style id=\"noire-shields\">").Append(string.Join(",\n", cosmetics.HideSelectors)).Append("{display:none!important}</style>");
                if (!cosmetics.GenericHide)
                    head.Append(open).Append(ClassIdProbe(cosmetics.Exceptions)).Append("</script>");
            }
        }

        if (owner.Enabled && site.Enabled && site.BlockScripts)
            head.Append("<meta http-equiv=\"Content-Security-Policy\" content=\"script-src 'none'\">");

        return head.Length == 0 ? null : new HtmlInjectFilter(head.ToString());
    }

    // The first nonce any of the response's policies gives scripts, or empty.
    private static string NonceOf(IResponse response)
    {
        var policies = response.Headers?.GetValues("Content-Security-Policy");
        if (policies == null)
            return string.Empty;

        foreach (var policy in policies)
        {
            var match = System.Text.RegularExpressions.Regex.Match(policy, "'nonce-([A-Za-z0-9+/=_-]+)'");
            if (match.Success)
                return match.Groups[1].Value;
        }

        return string.Empty;
    }

    // After the DOM exists, the page's classes and ids are sent back so generic cosmetic rules can be resolved.
    private static string ClassIdProbe(List<string> exceptions)
    {
        var ex = System.Text.Json.JsonSerializer.Serialize(exceptions);
        return "(()=>{const send=()=>{try{const cs=new Set(),ids=new Set();for(const e of document.querySelectorAll('[class],[id]')){if(e.id)ids.add(e.id);for(const c of e.classList)cs.add(c);if(cs.size>4000)break;}"
            + "window.CefSharp&&CefSharp.PostMessage({type:'noire-classes',classes:[...cs],ids:[...ids],exceptions:" + ex + "});}catch(e){}};"
            + "if(document.readyState==='loading')document.addEventListener('DOMContentLoaded',send);else send();})();";
    }
}

// Inserts a fragment where the document's head starts, once, and passes the rest through.
internal sealed class HtmlInjectFilter : IResponseFilter
{
    private const int LookAhead = 65536;

    private readonly byte[] fragment;
    private readonly MemoryStream held = new();
    private readonly Queue<byte[]> pending = new();
    private bool injected;

    public HtmlInjectFilter(string fragment)
    {
        this.fragment = Encoding.UTF8.GetBytes(fragment);
    }

    public bool InitFilter() => true;

    public FilterStatus Filter(Stream? dataIn, out long dataInRead, Stream dataOut, out long dataOutWritten)
    {
        dataInRead = 0;
        dataOutWritten = 0;

        if (dataIn != null && dataIn.Length > 0)
        {
            var chunk = new byte[dataIn.Length];
            var read = dataIn.Read(chunk, 0, chunk.Length);
            dataInRead = read;
            Consume(chunk.AsSpan(0, read), endOfInput: false);
        }
        else
        {
            Consume(ReadOnlySpan<byte>.Empty, endOfInput: true);
        }

        // Write what fits; the rest waits for the next call.
        while (pending.Count > 0)
        {
            var next = pending.Peek();
            var room = dataOut.Length - dataOut.Position;
            if (room <= 0)
                return FilterStatus.NeedMoreData;

            if (next.Length <= room)
            {
                dataOut.Write(next, 0, next.Length);
                dataOutWritten += next.Length;
                pending.Dequeue();
                continue;
            }

            dataOut.Write(next, 0, (int)room);
            dataOutWritten += room;
            pending.Dequeue();
            var rest = new byte[next.Length - room];
            Buffer.BlockCopy(next, (int)room, rest, 0, rest.Length);
            var others = pending.ToArray();
            pending.Clear();
            pending.Enqueue(rest);
            foreach (var other in others)
                pending.Enqueue(other);
            return FilterStatus.NeedMoreData;
        }

        return injected || held.Length == 0 ? FilterStatus.Done : FilterStatus.NeedMoreData;
    }

    private void Consume(ReadOnlySpan<byte> input, bool endOfInput)
    {
        if (injected)
        {
            if (input.Length > 0)
                pending.Enqueue(input.ToArray());
            return;
        }

        held.Write(input);
        var bytes = held.GetBuffer();
        var length = (int)held.Length;
        var at = InsertionPoint(bytes, length);
        if (at < 0 && !endOfInput && length < LookAhead)
            return; // more of the document may still show a head

        if (at < 0)
            at = 0;

        injected = true;
        if (at > 0)
            pending.Enqueue(bytes.AsSpan(0, at).ToArray());
        pending.Enqueue(fragment);
        if (length > at)
            pending.Enqueue(bytes.AsSpan(at, length - at).ToArray());
        held.SetLength(0);
    }

    // Right after the <head ...> tag; failing that, before <body; failing that, after the doctype and comments.
    private static int InsertionPoint(byte[] bytes, int length)
    {
        var head = IndexOfTag(bytes, length, "<head");
        if (head >= 0)
        {
            var close = Array.IndexOf(bytes, (byte)'>', head, length - head);
            return close >= 0 ? close + 1 : -1;
        }

        var body = IndexOfTag(bytes, length, "<body");
        if (body >= 0)
            return body;

        var html = IndexOfTag(bytes, length, "<html");
        if (html >= 0)
        {
            var close = Array.IndexOf(bytes, (byte)'>', html, length - html);
            return close >= 0 ? close + 1 : -1;
        }

        return -1;
    }

    private static int IndexOfTag(byte[] bytes, int length, string tag)
    {
        var t = Encoding.ASCII.GetBytes(tag);
        for (var i = 0; i + t.Length < length; i++)
        {
            var match = true;
            for (var j = 0; j < t.Length && match; j++)
            {
                var c = bytes[i + j];
                if (c >= 'A' && c <= 'Z')
                    c += 32;
                match = c == t[j];
            }

            if (match)
            {
                var after = bytes[i + t.Length];
                if (after == '>' || after == ' ' || after == '\n' || after == '\r' || after == '\t')
                    return i;
            }
        }

        return -1;
    }

    public void Dispose() => held.Dispose();
}
