using CefSharp;

namespace NoireLib.BrowserHost;

/// <summary>A link that wants a new window opens in the same page.</summary>
public sealed class PopupsInPlaceHandler : ILifeSpanHandler
{
    /// <inheritdoc/>
    public bool OnBeforePopup(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, string targetUrl, string targetFrameName, WindowOpenDisposition targetDisposition, bool userGesture, IPopupFeatures popupFeatures, IWindowInfo windowInfo, IBrowserSettings browserSettings, ref bool noJavascriptAccess, out IWebBrowser? newBrowser)
    {
        newBrowser = null;
        if (!string.IsNullOrEmpty(targetUrl))
            chromiumWebBrowser.Load(targetUrl);
        return true;
    }

    /// <inheritdoc/>
    public void OnAfterCreated(IWebBrowser chromiumWebBrowser, IBrowser browser)
    {
    }

    /// <inheritdoc/>
    public bool DoClose(IWebBrowser chromiumWebBrowser, IBrowser browser) => false;

    /// <inheritdoc/>
    public void OnBeforeClose(IWebBrowser chromiumWebBrowser, IBrowser browser)
    {
    }
}
