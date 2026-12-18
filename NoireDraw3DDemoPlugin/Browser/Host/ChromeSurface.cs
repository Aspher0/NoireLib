using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Text.Json;
using System.Web;
using CefSharp;
using CefSharp.OffScreen;
using NoireDraw3DDemoPlugin.Browser.Host.Shields;
using NoireLib.BrowserHost;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// One screen of the browser: the chrome (tabs, address bar, bookmarks, panels) over the active tab's page, on one
// texture. The chrome is a page of ours (noire://chrome) talking back through the Bridge; the tabs are pages.
internal sealed class ChromeSurface : HostSurface
{
    public const int ChromeHeight = 96;

    private readonly AppServices services;
    private readonly List<Tab> tabs = new();
    private readonly object sync = new();
    private readonly ChromiumWebBrowser chrome;
    private readonly SurfaceRenderer.Region chromeRegion;
    private int expandedHeight = ChromeHeight;
    private int active = -1;
    private ExtensionPopup? popup;
    private string dismissedPopup = string.Empty;
    private DateTime dismissedAt;
    private bool keyboardOnChrome;
    private bool keyboardOnPopup;
    private bool stateDirty;
    private DateTime lastPush;

    public ChromeSurface(SurfaceSetup setup, AppServices services)
        : base(setup)
    {
        this.services = services;
        services.Store.Changed += OnStoreChanged;
        services.Shields.Settings.Changed += OnStoreChanged;
        services.Downloads.Changed += OnStoreChanged;
        services.Extensions.Changed += OnStoreChanged;

        chromeRegion = Renderer.CreateRegion(0, ChromeHeight, overlay: true);
        Renderer.SetOverlayRows(ChromeHeight);
        chrome = new ChromiumWebBrowser(NoireScheme.ChromeUrl, automaticallyCreateBrowser: false, requestContext: Context)
        {
            RenderHandler = chromeRegion,
            MenuHandler = new NoContextMenuHandler(),
            LifeSpanHandler = new PopupsInPlaceHandler(),
        };
        chrome.JavascriptObjectRepository.Register("noire", new Bridge(this));
        chrome.BrowserInitialized += (_, _) =>
        {
            chrome.Size = new Size(Renderer.Width, ChromeHeight);
            PushState();
        };
        chrome.ConsoleMessage += (_, e) =>
        {
            if (e.Level >= LogSeverity.Warning)
                HostLog.Warn($"chrome page: {e.Message} ({e.Source}:{e.Line})");
        };
        using (var window = new WindowInfo { Width = setup.Width, Height = ChromeHeight })
        {
            window.SetAsWindowless(IntPtr.Zero);
            // Transparent: below its strip the chrome shows the page through, except where a panel draws.
            using var settings = new BrowserSettings { WindowlessFrameRate = 60, BackgroundColor = 0x00000000 };
            chrome.CreateBrowser(window, settings);
        }

        NewTab(string.IsNullOrWhiteSpace(setup.Url) || setup.Url == "about:blank" ? NoireScheme.NewTabUrl : setup.Url, select: true);
    }

    private Tab? Active
    {
        get
        {
            lock (sync)
                return active >= 0 && active < tabs.Count ? tabs[active] : null;
        }
    }

    public override PageView? ActivePage => Active?.Page;

    protected override IEnumerable<PageView> Pages
    {
        get
        {
            lock (sync)
            {
                var pages = new List<PageView>(tabs.Count);
                foreach (var tab in tabs)
                    pages.Add(tab.Page);
                return pages;
            }
        }
    }

    // ---- tabs

    public void NewTab(string url, bool select)
    {
        var target = Resolve(url);
        Tab tab;
        lock (sync)
        {
            var region = Renderer.CreateRegion(ChromeHeight, Math.Max(1, Renderer.Height - ChromeHeight), overlay: false);
            region.Active = false;
            tab = new Tab(this, target, region, services, OnAction, HeadFor);
            tab.Page.Muted = Muted;
            tab.Page.Zoom = Zoom;
            tab.CountsChanged += PushState;
            tab.FindResult += (count, index) => ChromeScript($"window.noireFindResult && window.noireFindResult({count},{index});");
            Track(tab.Page);
            tabs.Add(tab);
            if (select || active < 0)
                Activate(tabs.Count - 1);
        }

        tab.Page.Create();
        PushState();
    }

    // The user scripts for a document, and the install button on a Web Store detail page.
    private string HeadFor(string url)
    {
        var scripts = services.Scripts.InjectionFor(url);
        if (url.StartsWith("https://chromewebstore.google.com/detail/", StringComparison.OrdinalIgnoreCase))
            scripts += ";" + services.WebStoreScript;
        return scripts;
    }

    public void CloseTab(int index)
    {
        Tab? closing;
        bool empty;
        lock (sync)
        {
            if (index < 0 || index >= tabs.Count)
                return;

            closing = tabs[index];
            tabs.RemoveAt(index);
            if (tabs.Count == 0)
                active = -1;
            else if (active >= tabs.Count || active == index)
                Activate(Math.Min(index, tabs.Count - 1));
            else if (active > index)
                active--;
            empty = tabs.Count == 0;
        }

        closing.Dispose();
        if (empty)
        {
            NewTab(NoireScheme.NewTabUrl, select: true);
            return;
        }

        TabChanged();
    }

    public void SelectTab(int index)
    {
        lock (sync)
        {
            if (index < 0 || index >= tabs.Count || index == active)
                return;
            Activate(index);
        }

        TabChanged();
    }

    // Under the lock.
    private void Activate(int index)
    {
        if (active >= 0 && active < tabs.Count)
            tabs[active].Page.SetActive(false);
        active = index;
        tabs[active].Page.SetActive(true);
        keyboardOnChrome = false;
    }

    protected override void OnPageChanged(PageView page)
    {
        if (ReferenceEquals(ActivePage, page))
            TabChanged();
        else
            PushState();
    }

    private void TabChanged()
    {
        var tab = Active;
        if (tab == null)
            return;

        services.Store.Visited(tab.Url, tab.Title);
        services.Store.Titled(tab.Url, tab.Title);
        ReportPage(tab.Page);
        PushState();
    }

    protected override bool IsSyncable(string url) => base.IsSyncable(url) && !url.StartsWith("noire://", StringComparison.OrdinalIgnoreCase);

    private void OnStoreChanged() => PushState();

    // The chrome page's picture of the surface, and the plugin's. Throttled: tab events come in bursts.
    public void PushState()
    {
        if (IsDisposed || !chrome.IsBrowserInitialized)
            return;

        lock (sync)
        {
            if (DateTime.UtcNow - lastPush < TimeSpan.FromMilliseconds(40))
            {
                if (!stateDirty)
                {
                    stateDirty = true;
                    _ = System.Threading.Tasks.Task.Delay(50).ContinueWith(_ => PushState());
                }

                return;
            }

            stateDirty = false;
            lastPush = DateTime.UtcNow;
        }

        var tab = Active;
        object? shieldsState = null;
        if (tab != null)
        {
            var site = services.Shields.Settings.For(tab.Url);
            shieldsState = new
            {
                site = AdBlockFilter.HostOfUrl(tab.Url),
                enabled = site.Enabled,
                adblock = site.AdBlock,
                scripts = site.BlockScripts,
                cookies = site.Cookies,
                https = site.UpgradeHttps,
                ads = tab.Shields.BlockedAds,
                scriptsBlocked = tab.Shields.BlockedScripts,
                cookiesBlocked = tab.Shields.BlockedCookies,
                overridden = services.Shields.Settings.HasOverride(tab.Url),
            };
        }

        var downloads = new List<object>();
        foreach (var d in services.Downloads.Snapshot())
            downloads.Add(new { name = d.Name, path = d.Path, percent = d.Percent, done = d.Done, size = d.Size });

        var extensions = new List<object>();
        foreach (var e in services.Extensions.All())
        {
            if (e.Enabled)
                extensions.Add(new { id = e.Id, name = e.Name, pinned = e.Pinned, popup = e.Popup != null, icon = e.Icon == null ? null : $"noire://api/chrome-extension-icon?id={e.Id}" });
        }

        var tabList = TabsSnapshot(out var count, out var current);
        var state = new
        {
            tabs = tabList,
            active = current,
            canBack = tab?.Page.CanGoBack ?? false,
            canForward = tab?.Page.CanGoForward ?? false,
            bookmarks = services.Store.Bookmarks,
            zoom = Zoom,
            shields = shieldsState,
            downloads,
            extensions,
        };
        ChromeScript("window.noireState && window.noireState(" + JsonSerializer.Serialize(state) + ");");

        var blocked = tab == null ? 0 : tab.Shields.BlockedAds + tab.Shields.BlockedScripts;
        SendAppMessage(AppMessages.Stats, JsonSerializer.Serialize(new { tabs = count, active = current, blocked }));
    }

    private object[] TabsSnapshot(out int count, out int current)
    {
        lock (sync)
        {
            count = tabs.Count;
            current = active;
            var list = new object[tabs.Count];
            for (var i = 0; i < tabs.Count; i++)
                list[i] = new { title = tabs[i].Title, url = tabs[i].Url, loading = tabs[i].IsLoading };
            return list;
        }
    }

    // ---- navigation

    public override string Resolve(string text) => text.Trim().Length == 0 ? NoireScheme.NewTabUrl : base.Resolve(text);

    protected override string SearchUrl(string query) => services.Store.SearchUrl(query);

    public override void Navigate(string text)
    {
        var tab = Active;
        if (tab == null)
        {
            NewTab(text, select: true);
            return;
        }

        tab.Page.Load(Resolve(text));
        keyboardOnChrome = false;
    }

    public override void OnAppMessage(string name, string payload)
    {
        if (name == AppMessages.NewTab)
            NewTab(string.IsNullOrWhiteSpace(payload) ? NoireScheme.NewTabUrl : payload, select: true);
    }

    public void ToggleBookmark()
    {
        var tab = Active;
        if (tab != null)
            services.Store.ToggleBookmark(tab.Url, tab.Title);
    }

    public void RemoveBookmark(string url) => services.Store.RemoveBookmark(url);

    public void Find(string text, bool forward, bool matchCase) => Active?.Find(text, forward, matchCase);

    public void StopFind() => Active?.StopFind();

    public void OpenDownloadsFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{services.Downloads.Directory}\"") { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            HostLog.Warn($"downloads folder: {ex.Message}");
        }
    }

    // ---- shields

    public void SetShields(string json)
    {
        var tab = Active;
        if (tab == null)
            return;

        try
        {
            var root = JsonDocument.Parse(json).RootElement;
            var site = services.Shields.Settings.For(tab.Url);
            if (root.TryGetProperty("enabled", out var enabled))
                site.Enabled = enabled.GetBoolean();
            if (root.TryGetProperty("adblock", out var adblock))
                site.AdBlock = adblock.GetString() ?? site.AdBlock;
            if (root.TryGetProperty("scripts", out var scripts))
                site.BlockScripts = scripts.GetBoolean();
            if (root.TryGetProperty("cookies", out var cookies))
                site.Cookies = cookies.GetString() ?? site.Cookies;
            if (root.TryGetProperty("https", out var https))
                site.UpgradeHttps = https.GetBoolean();
            services.Shields.Settings.Set(tab.Url, site);
            tab.Page.Reload(false);
        }
        catch (Exception ex)
        {
            HostLog.Warn($"shields json: {ex.Message}");
        }
    }

    public void ResetShields()
    {
        var tab = Active;
        if (tab == null)
            return;

        services.Shields.Settings.Reset(tab.Url);
        tab.Page.Reload(false);
    }

    // noire://action/... links from the internal pages. True when handled, and the navigation is cancelled.
    private bool OnAction(string url)
    {
        if (!url.StartsWith("noire://action/", StringComparison.OrdinalIgnoreCase))
            return false;

        var uri = new Uri(url);
        var query = HttpUtility.ParseQueryString(uri.Query);
        switch (uri.AbsolutePath.Trim('/'))
        {
            case "navigate":
                Navigate(query["url"] ?? string.Empty);
                break;
            case "newtab":
                NewTab(query["url"] ?? NoireScheme.NewTabUrl, select: true);
                break;
            case "clear-history":
                services.Store.ClearHistory();
                Active?.Page.Reload(false);
                break;
            case "unbookmark":
                services.Store.RemoveBookmark(query["url"] ?? string.Empty);
                Active?.Page.Reload(false);
                break;
            case "reload":
                Active?.Page.Reload(false);
                break;
        }

        return true;
    }

    // ---- extensions

    // An extension's toolbar button: its popup under the button, or its options in a tab. A second click closes it.
    public void OpenExtension(string id, int right, int bottom)
    {
        var entry = services.Extensions.All().Find(e => e.Id == id && e.Enabled);
        if (entry == null)
            return;

        if (dismissedPopup == id && DateTime.UtcNow - dismissedAt < TimeSpan.FromMilliseconds(400))
            return;

        CloseExtensionPopup();
        if (entry.Popup == null)
        {
            if (entry.Options != null)
                NewTab(ChromeExtensions.PageUrl(id, entry.Options), select: true);
            return;
        }

        var opened = new ExtensionPopup(this, id, ChromeExtensions.PageUrl(id, entry.Popup), right, bottom);
        lock (sync)
            popup = opened;
        keyboardOnPopup = true;
        keyboardOnChrome = false;
    }

    // The open popup, or only that one when given.
    public void CloseExtensionPopup(ExtensionPopup? only = null)
    {
        ExtensionPopup? closing;
        lock (sync)
        {
            if (popup == null || (only != null && !ReferenceEquals(popup, only)))
                return;

            closing = popup;
            popup = null;
        }

        keyboardOnPopup = false;
        closing.Dispose();
    }

    public void PinExtension(string id, bool pinned) => services.Extensions.SetPinned(id, pinned);

    // ---- size and settings

    protected override void Layout()
    {
        CloseExtensionPopup();
        if (chrome.IsBrowserInitialized)
            chrome.Size = new Size(Renderer.Width, expandedHeight);

        lock (sync)
        {
            var height = Math.Max(1, Renderer.Height - ChromeHeight);
            foreach (var tab in tabs)
            {
                tab.Page.Region.Move(ChromeHeight, height);
                tab.Page.Resize(Renderer.Width, height);
            }
        }
    }

    // A panel open in the chrome: the strip grows over the page, composed over it where the panel draws.
    public void ExpandChrome(int height)
    {
        height = Math.Clamp(height, ChromeHeight, Renderer.Height);
        if (height == expandedHeight)
            return;

        expandedHeight = height;
        chromeRegion.Move(0, height);
        Renderer.SetOverlayRows(height);
        if (chrome.IsBrowserInitialized)
            chrome.Size = new Size(Renderer.Width, height);
    }

    public override void SetZoom(float zoom)
    {
        base.SetZoom(zoom);
        PushState();
    }

    // ---- input: an extension's popup, the chrome strip or the page, by where the pointer is

    private IBrowserHost? Route(ref int x, ref int y, out bool onChrome, out bool onPopup)
    {
        var open = popup;
        onPopup = open != null && open.Contains(x, y);
        if (onPopup)
        {
            onChrome = false;
            x -= open!.X;
            y -= open.Y;
            return open.Host;
        }

        onChrome = y < expandedHeight;
        if (onChrome)
            return chrome.IsBrowserInitialized ? chrome.GetBrowserHost() : null;

        y -= ChromeHeight;
        return ActivePage?.Host;
    }

    public override void MouseMove(int x, int y, CefEventFlags modifiers)
    {
        var host = Route(ref x, ref y, out _, out _);
        host?.SendMouseMoveEvent(new MouseEvent(x, y, modifiers), false);
    }

    public override void MouseLeave()
    {
        if (chrome.IsBrowserInitialized)
            chrome.GetBrowserHost()?.SendMouseMoveEvent(new MouseEvent(-1, -1, CefEventFlags.None), true);
        popup?.Host?.SendMouseMoveEvent(new MouseEvent(-1, -1, CefEventFlags.None), true);
        base.MouseLeave();
    }

    public override void MouseButton(int x, int y, MouseButtonType button, bool down, int clickCount, CefEventFlags modifiers)
    {
        var host = Route(ref x, ref y, out var onChrome, out var onPopup);
        if (down)
        {
            // A press outside the popup closes it, as in Chrome; on its own button that press is the closing one.
            if (!onPopup && popup is { } open)
            {
                dismissedPopup = open.Id;
                dismissedAt = DateTime.UtcNow;
                CloseExtensionPopup();
            }

            if (!onChrome && expandedHeight > ChromeHeight)
                ChromeScript("window.noireClosePanels && window.noireClosePanels();");

            keyboardOnPopup = onPopup;
            keyboardOnChrome = onChrome;
            if (chrome.IsBrowserInitialized)
                chrome.GetBrowserHost()?.SetFocus(onChrome);
            ActivePage?.Host?.SetFocus(!onChrome && !onPopup);
            popup?.Host?.SetFocus(onPopup);
        }

        host?.SendMouseClickEvent(new MouseEvent(x, y, modifiers), button, !down, Math.Max(1, clickCount));
    }

    public override void Wheel(int x, int y, int deltaX, int deltaY, CefEventFlags modifiers)
    {
        var host = Route(ref x, ref y, out _, out _);
        host?.SendMouseWheelEvent(new MouseEvent(x, y, modifiers), deltaX, deltaY);
    }

    // Browser shortcuts are the surface's; the rest goes to whichever part was clicked last.
    public override void Key(int virtualKey, int scanCode, bool down, bool system, CefEventFlags modifiers)
    {
        if (down && Shortcut(virtualKey, modifiers))
            return;

        KeyboardHost()?.SendKeyEvent(KeyEvent(virtualKey, scanCode, down, system, modifiers));
    }

    private bool Shortcut(int virtualKey, CefEventFlags modifiers)
    {
        var ctrl = (modifiers & CefEventFlags.ControlDown) != 0;
        var shift = (modifiers & CefEventFlags.ShiftDown) != 0;
        if (ctrl)
        {
            switch (virtualKey)
            {
                case 0x54: // T
                    NewTab(NoireScheme.NewTabUrl, select: true);
                    return true;
                case 0x57: // W
                    CloseTab(active);
                    return true;
                case 0x4C: // L
                    FocusChrome("window.noireFocusAddress && window.noireFocusAddress();");
                    return true;
                case 0x46: // F
                    FocusChrome("window.noireFind && window.noireFind();");
                    return true;
                case 0x48: // H
                    NewTab(NoireScheme.HistoryUrl, select: true);
                    return true;
                case 0x09: // Tab
                    lock (sync)
                    {
                        if (tabs.Count > 1)
                            Activate(shift ? (active - 1 + tabs.Count) % tabs.Count : (active + 1) % tabs.Count);
                    }

                    TabChanged();
                    return true;
                case 0x52: // R
                    Reload(shift);
                    return true;
                case 0xBB or 0x6B: // + / numpad +
                    SetZoom(Zoom + 0.1f);
                    return true;
                case 0xBD or 0x6D: // - / numpad -
                    SetZoom(Zoom - 0.1f);
                    return true;
                case 0x30 or 0x60: // 0
                    SetZoom(1f);
                    return true;
            }
        }

        switch (virtualKey)
        {
            case 0x74: // F5
                Reload(false);
                return true;
            case 0x1B when popup != null: // Escape closes a popup, then a panel
                CloseExtensionPopup();
                return true;
            case 0x1B when expandedHeight > ChromeHeight:
                ChromeScript("window.noireClosePanels && window.noireClosePanels();");
                return true;
        }

        if ((modifiers & CefEventFlags.AltDown) != 0)
        {
            if (virtualKey == 0x25)
            {
                Back();
                return true;
            }

            if (virtualKey == 0x27)
            {
                Forward();
                return true;
            }
        }

        return false;
    }

    private void FocusChrome(string script)
    {
        keyboardOnChrome = true;
        if (chrome.IsBrowserInitialized)
            chrome.GetBrowserHost()?.SetFocus(true);
        ChromeScript(script);
    }

    private IBrowserHost? KeyboardHost()
    {
        if (keyboardOnPopup && popup?.Host is { } onPopup)
            return onPopup;

        return keyboardOnChrome ? (chrome.IsBrowserInitialized ? chrome.GetBrowserHost() : null) : ActivePage?.Host;
    }

    public override void Char(int codePoint, CefEventFlags modifiers) => KeyboardHost()?.SendKeyEvent(CharEvent(codePoint, modifiers));

    public override void SetFocus(bool focused)
    {
        if (!focused)
        {
            if (chrome.IsBrowserInitialized)
                chrome.GetBrowserHost()?.SetFocus(false);
            ActivePage?.Host?.SetFocus(false);
            popup?.Host?.SetFocus(false);
            return;
        }

        KeyboardHost()?.SetFocus(true);
    }

    private void ChromeScript(string script)
    {
        try
        {
            if (chrome.IsBrowserInitialized)
                chrome.GetMainFrame()?.ExecuteJavaScriptAsync(script);
        }
        catch (Exception ex)
        {
            HostLog.Warn($"chrome script: {ex.Message}");
        }
    }

    protected override void DisposePages()
    {
        services.Store.Changed -= OnStoreChanged;
        services.Shields.Settings.Changed -= OnStoreChanged;
        services.Downloads.Changed -= OnStoreChanged;
        services.Extensions.Changed -= OnStoreChanged;
        CloseExtensionPopup();
        List<Tab> closing;
        lock (sync)
        {
            closing = new List<Tab>(tabs);
            tabs.Clear();
            active = -1;
        }

        foreach (var tab in closing)
            tab.Dispose();

        chrome.RenderHandler = null;
        chrome.Dispose();
    }
}
