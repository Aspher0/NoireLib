using System;
using CefSharp;
using CefSharp.Handler;

namespace NoireLib.BrowserHost;

/// <summary>A page's request handler. Derive from it to filter requests; it reports a dead renderer so the page reloads.</summary>
public class PageRequestHandler : RequestHandler
{
    /// <summary>Raised on a CEF thread when the page's renderer process ended.</summary>
    public event Action? RendererGone;

    /// <inheritdoc/>
    protected override void OnRenderProcessTerminated(IWebBrowser chromiumWebBrowser, IBrowser browser, CefTerminationStatus status, int errorCode, string errorMessage)
        => RendererGone?.Invoke();
}
