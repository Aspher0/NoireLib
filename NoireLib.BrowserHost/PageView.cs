using System;
using System.Collections.Generic;
using System.Drawing;
using CefSharp;
using CefSharp.OffScreen;

namespace NoireLib.BrowserHost;

/// <summary>
/// One web page painting into a region of a surface. Set <see cref="Browser"/>'s handlers before <see cref="Create"/>;
/// a request handler deriving from <see cref="PageRequestHandler"/> keeps crash recovery.
/// </summary>
public sealed class PageView : IDisposable
{
    private readonly System.Diagnostics.Stopwatch age = System.Diagnostics.Stopwatch.StartNew();
    private string? pendingUrl;
    private bool muted;
    private float zoom = 1f;
    private bool disposed;

    /// <summary>A page for a surface, not yet created.</summary>
    public PageView(HostSurface owner, string url, SurfaceRenderer.Region region)
    {
        Owner = owner;
        Region = region;
        Url = url;
        Browser = new ChromiumWebBrowser(url, automaticallyCreateBrowser: false, requestContext: owner.Context)
        {
            RenderHandler = region,
            RequestHandler = new PageRequestHandler(),
            MenuHandler = new NoContextMenuHandler(),
            LifeSpanHandler = new PopupsInPlaceHandler(),
            RenderProcessMessageHandler = new SyncInjector(this),
        };

        Browser.BrowserInitialized += (_, _) =>
        {
            Initialized = true;
            HostLog.Info($"page of surface {owner.Id} created in {age.ElapsedMilliseconds} ms");
            Browser.Size = new Size(region.GetViewRect().Width, region.Height);
            Browser.GetBrowserHost()?.SetAudioMuted(muted);
            if (Math.Abs(zoom - 1f) > 1e-3f)
                Browser.GetBrowserHost()?.SetZoomLevel(ZoomLevel(zoom));
            if (pendingUrl != null)
            {
                // A navigation asked before Chromium was up.
                Browser.Load(pendingUrl);
                pendingUrl = null;
            }

            Changed?.Invoke();
        };
        Browser.LoadingStateChanged += (_, e) =>
        {
            IsLoading = e.IsLoading;
            CanGoBack = e.CanGoBack;
            CanGoForward = e.CanGoForward;
            Changed?.Invoke();
        };
        Browser.TitleChanged += (_, e) =>
        {
            Title = e.Title ?? string.Empty;
            Changed?.Invoke();
        };
        Browser.AddressChanged += (_, e) =>
        {
            Url = e.Address ?? string.Empty;
            Changed?.Invoke();
        };
        Browser.ConsoleMessage += (_, e) => Console?.Invoke($"{(int)e.Level}{e.Message}");
        Browser.JavascriptMessageReceived += (_, e) => OnMessage(e);
    }

    /// <summary>The surface the page belongs to.</summary>
    public HostSurface Owner { get; }

    /// <summary>The rows the page paints.</summary>
    public SurfaceRenderer.Region Region { get; }

    /// <summary>The browser itself: handlers, events, everything CefSharp offers.</summary>
    public ChromiumWebBrowser Browser { get; }

    /// <summary>The page's address.</summary>
    public string Url { get; private set; }

    /// <summary>The page's title.</summary>
    public string Title { get; private set; } = string.Empty;

    /// <summary>Whether the page is loading.</summary>
    public bool IsLoading { get; private set; }

    /// <summary>Whether there is a page to go back to.</summary>
    public bool CanGoBack { get; private set; }

    /// <summary>Whether there is a page to go forward to.</summary>
    public bool CanGoForward { get; private set; }

    /// <summary>Whether Chromium has created the browser.</summary>
    public bool Initialized { get; private set; }

    /// <summary>Whether the sync script runs in this page (default true), while the surface's sync is on.</summary>
    public bool InjectSync { get; set; } = true;

    /// <summary>The browser host for input and focus, or null before creation.</summary>
    public IBrowserHost? Host => Initialized && !disposed ? Browser.GetBrowserHost() : null;

    /// <summary>Gets or sets whether the page is muted.</summary>
    public bool Muted
    {
        get => muted;
        set
        {
            muted = value;
            Host?.SetAudioMuted(value);
        }
    }

    /// <summary>Gets or sets the page zoom, 1 for none.</summary>
    public float Zoom
    {
        get => zoom;
        set
        {
            zoom = value <= 0f ? 1f : value;
            Host?.SetZoomLevel(ZoomLevel(zoom));
        }
    }

    /// <summary>Raised on a CEF thread when the title, address or loading state changed.</summary>
    public event Action? Changed;

    /// <summary>Raised on a CEF thread when the page's renderer died.</summary>
    public event Action? Crashed;

    /// <summary>Raised on a CEF thread for each console line: the level digit, then the text.</summary>
    public event Action<string>? Console;

    /// <summary>Raised on a CEF thread with each sync event the page reports.</summary>
    public event Action<string>? Sync;

    /// <summary>Raised on a CEF thread for every other <c>CefSharp.PostMessage</c> object carrying a <c>type</c>, with its frame.</summary>
    public event Action<IDictionary<string, object>, IFrame>? Message;

    // CEF's zoom levels are powers of 1.2.
    internal static double ZoomLevel(float scale) => Math.Log(scale) / Math.Log(1.2);

    private void OnMessage(JavascriptMessageReceivedEventArgs e)
    {
        try
        {
            if (e.Message is not IDictionary<string, object> message || !message.TryGetValue("type", out var type))
                return;

            if (type as string == "noire-sync")
                Sync?.Invoke(message.TryGetValue("json", out var json) ? json as string ?? string.Empty : string.Empty);
            else
                Message?.Invoke(message, e.Frame);
        }
        catch (Exception ex)
        {
            HostLog.Warn($"page message: {ex.Message}");
        }
    }

    /// <summary>Creates the browser with the handlers set so far.</summary>
    public void Create()
    {
        if (Browser.RequestHandler is PageRequestHandler handler)
            handler.RendererGone += () => Crashed?.Invoke();

        using var window = new WindowInfo { Width = Region.GetViewRect().Width, Height = Region.Height };
        window.SetAsWindowless(IntPtr.Zero);
        using var settings = new BrowserSettings { WindowlessFrameRate = 60, BackgroundColor = 0xFFFFFFFF };
        Browser.CreateBrowser(window, settings);
    }

    /// <summary>Loads an address, now or once the browser exists.</summary>
    public void Load(string url)
    {
        Url = url;
        if (Initialized)
            Browser.Load(url);
        else
            pendingUrl = url;
    }

    /// <summary>Goes back. Nothing before the browser exists.</summary>
    public void Back()
    {
        if (Initialized && !disposed)
            Browser.Back();
    }

    /// <summary>Goes forward. Nothing before the browser exists.</summary>
    public void Forward()
    {
        if (Initialized && !disposed)
            Browser.Forward();
    }

    /// <summary>Reloads; before the browser exists, the page simply loads when it does.</summary>
    public void Reload(bool ignoreCache)
    {
        if (Initialized && !disposed)
            Browser.Reload(ignoreCache);
    }

    /// <summary>Stops loading. Nothing before the browser exists.</summary>
    public void Stop()
    {
        if (Initialized && !disposed)
            Browser.Stop();
    }

    /// <summary>Runs script in the main frame.</summary>
    public void Script(string javascript)
    {
        if (Initialized && !disposed)
            Browser.GetMainFrame()?.ExecuteJavaScriptAsync(javascript);
    }

    /// <summary>Shows or hides the page: hidden, it stops painting and rendering.</summary>
    public void SetActive(bool active)
    {
        Region.Active = active;
        Host?.WasHidden(!active);
        if (active)
            Host?.Invalidate(PaintElementType.View);
    }

    /// <summary>Resizes the browser to its region's new size.</summary>
    public void Resize(int width, int height)
    {
        if (Initialized)
            Browser.Size = new Size(width, height);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        Browser.RenderHandler = null;
        Browser.Dispose();
    }

    // The sync script runs as each main-frame context is created, before the page's own scripts as a rule.
    private sealed class SyncInjector : IRenderProcessMessageHandler
    {
        private readonly PageView page;

        public SyncInjector(PageView page)
        {
            this.page = page;
        }

        public void OnContextCreated(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame)
        {
            var script = page.Owner.Environment.SyncScript;
            if (frame.IsMain && page.InjectSync && page.Owner.SyncEnabled && script.Length > 0)
                frame.ExecuteJavaScriptAsync(script);
        }

        public void OnContextReleased(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame)
        {
        }

        public void OnFocusedNodeChanged(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IDomNode node)
        {
        }

        public void OnUncaughtException(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, JavascriptException exception)
        {
        }
    }
}
