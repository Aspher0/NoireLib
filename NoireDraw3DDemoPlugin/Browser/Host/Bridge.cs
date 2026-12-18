using System;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// What the chrome page can ask of its surface: bound into it as window.noire. Names camel-case in JavaScript.
internal sealed class Bridge
{
    private readonly ChromeSurface surface;

    public Bridge(ChromeSurface surface)
    {
        this.surface = surface;
    }

    public void Ready() => surface.PushState();

    public void Navigate(string url) => surface.Navigate(url);

    public void Back() => surface.Back();

    public void Forward() => surface.Forward();

    public void Reload() => surface.Reload(false);

    public void Stop() => surface.Stop();

    public void NewTab(string url) => surface.NewTab(string.IsNullOrWhiteSpace(url) ? NoireScheme.NewTabUrl : url, select: true);

    public void CloseTab(int index) => surface.CloseTab(index);

    public void SelectTab(int index) => surface.SelectTab(index);

    public void ToggleBookmark() => surface.ToggleBookmark();

    public void RemoveBookmark(string url) => surface.RemoveBookmark(url);

    // The chrome strip grows over the page while a panel is open.
    public void Expand(int height) => surface.ExpandChrome(height);

    public void SetShields(string json) => surface.SetShields(json);

    public void ResetShields() => surface.ResetShields();

    public void Find(string text, bool forward, bool matchCase) => surface.Find(text, forward, matchCase);

    public void StopFind() => surface.StopFind();

    public void Zoom(double scale) => surface.SetZoom((float)scale);

    public void OpenDownloads() => surface.OpenDownloadsFolder();

    // An extension's button: right edge and bottom of the button, in surface pixels.
    public void OpenExtension(string id, int right, int bottom) => surface.OpenExtension(id, right, bottom);

    public void PinExtension(string id, bool pinned) => surface.PinExtension(id, pinned);
}
