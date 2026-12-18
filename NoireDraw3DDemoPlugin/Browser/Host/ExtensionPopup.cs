using System;
using CefSharp;
using CefSharp.OffScreen;
using NoireLib.BrowserHost;
using CefSize = CefSharp.Structs.Size;
using DrawingSize = System.Drawing.Size;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// An extension's popup under its toolbar button: its own browser in the profile, in a floating region over the page,
// sized to its content within Chrome's bounds, its top-right corner on the anchor.
internal sealed class ExtensionPopup : IDisposable
{
    private static readonly CefSize MinSize = new(25, 25);
    private static readonly CefSize MaxSize = new(800, 600);

    private readonly ChromeSurface owner;
    private readonly SurfaceRenderer.Region region;
    private readonly int anchorRight;
    private readonly int anchorTop;
    private bool disposed;

    public ExtensionPopup(ChromeSurface owner, string id, string url, int anchorRight, int anchorTop)
    {
        this.owner = owner;
        this.anchorRight = anchorRight;
        this.anchorTop = anchorTop;
        Id = id;
        region = owner.Renderer.CreateFloatingRegion();
        Browser = new ChromiumWebBrowser(url, automaticallyCreateBrowser: false, requestContext: owner.Context)
        {
            RenderHandler = region,
            MenuHandler = new NoContextMenuHandler(),
            DisplayHandler = new Sizing(this),
            LifeSpanHandler = new Closing(this),
        };
        Browser.BrowserInitialized += (_, _) =>
        {
            var host = Browser.GetBrowserHost();
            host?.SetAutoResizeEnabled(true, MinSize, MaxSize);
            host?.SetFocus(true);
        };

        using var window = new WindowInfo { Width = MinSize.Width, Height = MinSize.Height };
        window.SetAsWindowless(IntPtr.Zero);
        using var settings = new BrowserSettings { WindowlessFrameRate = 60, BackgroundColor = 0xFFFFFFFF };
        Browser.CreateBrowser(window, settings);
    }

    public string Id { get; }

    public ChromiumWebBrowser Browser { get; }

    public IBrowserHost? Host => !disposed && Browser.IsBrowserInitialized ? Browser.GetBrowserHost() : null;

    // In surface pixels; false until the popup has a size.
    public bool Contains(int x, int y) => region.Shown && x >= region.X && x < region.X + region.Width && y >= region.Y && y < region.Y + region.Height;

    public int X => region.X;

    public int Y => region.Y;

    private void Fit(CefSize size)
    {
        if (disposed)
            return;

        var width = Math.Clamp(size.Width, MinSize.Width, MaxSize.Width);
        var height = Math.Clamp(size.Height, MinSize.Height, MaxSize.Height);
        var x = Math.Clamp(anchorRight - width, 0, Math.Max(0, owner.Renderer.Width - width));
        region.Place(x, anchorTop, width, height);
        Browser.Size = new DrawingSize(width, height);
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        region.Hide();
        Browser.RenderHandler = null;
        Browser.Dispose();
    }

    private sealed class Sizing : CefSharp.Handler.DisplayHandler
    {
        private readonly ExtensionPopup popup;

        public Sizing(ExtensionPopup popup)
        {
            this.popup = popup;
        }

        protected override bool OnAutoResize(IWebBrowser chromiumWebBrowser, IBrowser browser, CefSize newSize)
        {
            popup.Fit(newSize);
            return true;
        }
    }

    // Not from inside one of the browser's own callbacks.
    private void CloseLater() => _ = System.Threading.Tasks.Task.Run(() => owner.CloseExtensionPopup(this));

    // Links the popup opens become tabs and close it; window.close() closes it.
    private sealed class Closing : ILifeSpanHandler
    {
        private readonly ExtensionPopup popup;

        public Closing(ExtensionPopup popup)
        {
            this.popup = popup;
        }

        public bool OnBeforePopup(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, string targetUrl, string targetFrameName, WindowOpenDisposition targetDisposition, bool userGesture, IPopupFeatures popupFeatures, IWindowInfo windowInfo, IBrowserSettings browserSettings, ref bool noJavascriptAccess, out IWebBrowser? newBrowser)
        {
            newBrowser = null;
            if (!string.IsNullOrEmpty(targetUrl))
                popup.owner.NewTab(targetUrl, select: true);
            popup.CloseLater();
            return true;
        }

        public void OnAfterCreated(IWebBrowser chromiumWebBrowser, IBrowser browser)
        {
        }

        public bool DoClose(IWebBrowser chromiumWebBrowser, IBrowser browser)
        {
            if (!popup.disposed)
                popup.CloseLater();
            return false;
        }

        public void OnBeforeClose(IWebBrowser chromiumWebBrowser, IBrowser browser)
        {
        }
    }
}
