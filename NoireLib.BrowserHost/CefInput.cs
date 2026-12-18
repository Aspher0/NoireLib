using CefSharp;
using NoireLib.Browser.Shared;

namespace NoireLib.BrowserHost;

// The wire's input enums in CEF's terms.
internal static class CefInput
{
    public static CefEventFlags Flags(BrowserModifiers modifiers)
    {
        var flags = CefEventFlags.None;
        if ((modifiers & BrowserModifiers.Shift) != 0)
            flags |= CefEventFlags.ShiftDown;
        if ((modifiers & BrowserModifiers.Control) != 0)
            flags |= CefEventFlags.ControlDown;
        if ((modifiers & BrowserModifiers.Alt) != 0)
            flags |= CefEventFlags.AltDown;
        if ((modifiers & BrowserModifiers.LeftButton) != 0)
            flags |= CefEventFlags.LeftMouseButton;
        if ((modifiers & BrowserModifiers.MiddleButton) != 0)
            flags |= CefEventFlags.MiddleMouseButton;
        if ((modifiers & BrowserModifiers.RightButton) != 0)
            flags |= CefEventFlags.RightMouseButton;
        return flags;
    }

    public static MouseButtonType Button(BrowserMouseButton button) => button switch
    {
        BrowserMouseButton.Middle => MouseButtonType.Middle,
        BrowserMouseButton.Right => MouseButtonType.Right,
        _ => MouseButtonType.Left,
    };
}
