using CefSharp;

namespace NoireLib.BrowserHost;

/// <summary>No context menu: an offscreen page has no window to show one in.</summary>
public sealed class NoContextMenuHandler : IContextMenuHandler
{
    /// <inheritdoc/>
    public void OnBeforeContextMenu(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IContextMenuParams parameters, IMenuModel model) => model.Clear();

    /// <inheritdoc/>
    public bool OnContextMenuCommand(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IContextMenuParams parameters, CefMenuCommand commandId, CefEventFlags eventFlags) => false;

    /// <inheritdoc/>
    public void OnContextMenuDismissed(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame)
    {
    }

    /// <inheritdoc/>
    public bool RunContextMenu(IWebBrowser chromiumWebBrowser, IBrowser browser, IFrame frame, IContextMenuParams parameters, IMenuModel model, IRunContextMenuCallback callback) => false;
}
