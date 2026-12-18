using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using CefSharp;
using NoireLib.Browser.Shared;

namespace NoireLib.BrowserHost;

/// <summary>
/// One screen in the host, the other end of the plugin's <c>BrowserSurface</c>: a texture, the pages painting into it,
/// and the plugin's commands. The defaults drive <see cref="ActivePage"/> filling the texture; override to draw more.
/// </summary>
public abstract class HostSurface : IDisposable
{
    private readonly Action<byte[]> sink;
    private string syncedUrl = string.Empty;

    /// <summary>Creates the texture and wires the cursor.</summary>
    protected HostSurface(SurfaceSetup setup)
    {
        Setup = setup;
        Id = setup.Id;
        sink = setup.Sink;
        Muted = setup.Muted;
        Zoom = setup.Zoom;
        Renderer = new SurfaceRenderer(setup.Environment.Device, setup.Width, setup.Height);
        Renderer.CursorChanged += cursor => Send(w => new CursorEvent(Id, cursor).Write(w));
    }

    /// <summary>The surface's id, shared with the plugin.</summary>
    public int Id { get; }

    /// <summary>What the plugin asked for.</summary>
    public SurfaceSetup Setup { get; }

    /// <summary>The host's shared state.</summary>
    public HostEnvironment Environment => Setup.Environment;

    /// <summary>The texture the pages paint into.</summary>
    public SurfaceRenderer Renderer { get; }

    /// <summary>The context new pages use: the persistent profile, or null (the global in-memory context) when incognito.</summary>
    public RequestContext? Context => Setup.Incognito ? null : Environment.Profile;

    /// <summary>Whether the pages are muted.</summary>
    public bool Muted { get; private set; }

    /// <summary>Page zoom, 1 for none.</summary>
    public float Zoom { get; private set; }

    /// <summary>Whether pages report sync events (default true).</summary>
    public bool SyncEnabled { get; private set; } = true;

    /// <summary>Whether the surface is disposed.</summary>
    public bool IsDisposed { get; private set; }

    /// <summary>The page the plugin's commands and the pointer reach, or null.</summary>
    public abstract PageView? ActivePage { get; }

    /// <summary>Every page of the surface, for mute and zoom. The default is the active page.</summary>
    protected virtual IEnumerable<PageView> Pages
    {
        get
        {
            if (ActivePage is { } page)
                yield return page;
        }
    }

    // ---- events to the plugin

    /// <summary>Sends the texture's handle and size; again after the texture changed.</summary>
    protected void SendTexture() => Send(w => new TextureEvent(Id, Renderer.SharedHandle, Renderer.Width, Renderer.Height).Write(w));

    /// <summary>Sends a message to the plugin's app.</summary>
    protected void SendAppMessage(string name, string payload) => Send(w => new AppMessageEvent(Id, name, payload).Write(w));

    /// <summary>Reports a page's title, address and loading state, and a navigation as a sync event.</summary>
    protected void ReportPage(PageView page)
    {
        Send(w => new LoadingEvent(Id, page.IsLoading, page.CanGoBack, page.CanGoForward).Write(w));
        Send(w => new TextEvent(BrowserEvent.Title, Id, page.Title).Write(w));
        Send(w => new TextEvent(BrowserEvent.Url, Id, page.Url).Write(w));
        if (SyncEnabled && page.Url != syncedUrl && IsSyncable(page.Url))
        {
            // Another screen navigates before it replays anything else on the page.
            syncedUrl = page.Url;
            var json = JsonSerializer.Serialize(new { kind = "nav", url = page.Url, t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            Send(w => new TextEvent(BrowserEvent.Sync, Id, json).Write(w));
        }
    }

    /// <summary>Whether a page at this address takes part in sync. The default excludes internal pages.</summary>
    protected virtual bool IsSyncable(string url)
        => url.Length > 0 && !url.StartsWith("about:", StringComparison.OrdinalIgnoreCase) && !url.StartsWith("devtools:", StringComparison.OrdinalIgnoreCase);

    internal void Announce() => SendTexture();

    private void Send(Action<BinaryWriter> write)
    {
        if (!IsDisposed)
            sink(BrowserWire.Frame(write));
    }

    // ---- pages

    /// <summary>Routes a page's events: the active page reports to the plugin, a crashed page reloads.</summary>
    protected void Track(PageView page)
    {
        page.Changed += () =>
        {
            if (!IsDisposed)
                OnPageChanged(page);
        };
        page.Console += text => Send(w => new TextEvent(BrowserEvent.Console, Id, text).Write(w));
        page.Sync += json =>
        {
            if (SyncEnabled && ReferenceEquals(ActivePage, page))
                Send(w => new TextEvent(BrowserEvent.Sync, Id, json).Write(w));
        };
        page.Crashed += () =>
        {
            Send(w => new IdEvent(BrowserEvent.Crashed, Id).Write(w));
            page.Reload(false);
        };
    }

    /// <summary>A tracked page changed title, address or loading state. The default reports the active page.</summary>
    protected virtual void OnPageChanged(PageView page)
    {
        if (ReferenceEquals(ActivePage, page))
            ReportPage(page);
    }

    /// <summary>The address typed text stands for: as is when it has a scheme, a site when it looks like a host, a search otherwise.</summary>
    public virtual string Resolve(string text)
    {
        var target = text.Trim();
        if (target.Length == 0)
            return "about:blank";

        if (target.Contains("://", StringComparison.Ordinal) || target.StartsWith("about:", StringComparison.OrdinalIgnoreCase))
            return target;

        if (target.Contains(' ') || !target.Contains('.'))
            return SearchUrl(target);

        return "https://" + target;
    }

    /// <summary>Where a search goes. The default is DuckDuckGo.</summary>
    protected virtual string SearchUrl(string query) => "https://duckduckgo.com/?q=" + Uri.EscapeDataString(query);

    // ---- commands from the plugin

    /// <summary>Loads typed text in the active page.</summary>
    public virtual void Navigate(string text) => ActivePage?.Load(Resolve(text));

    /// <summary>Goes back in the active page.</summary>
    public virtual void Back() => ActivePage?.Back();

    /// <summary>Goes forward in the active page.</summary>
    public virtual void Forward() => ActivePage?.Forward();

    /// <summary>Reloads the active page.</summary>
    public virtual void Reload(bool ignoreCache) => ActivePage?.Reload(ignoreCache);

    /// <summary>Stops loading the active page.</summary>
    public virtual void Stop() => ActivePage?.Stop();

    /// <summary>Runs script in the active page.</summary>
    public virtual void RunScript(string javascript) => ActivePage?.Script(javascript);

    /// <summary>Mutes every page.</summary>
    public virtual void SetMuted(bool muted)
    {
        Muted = muted;
        foreach (var page in Pages)
            page.Muted = muted;
    }

    /// <summary>Zooms every page.</summary>
    public virtual void SetZoom(float zoom)
    {
        Zoom = Math.Clamp(zoom <= 0f ? 1f : zoom, 0.25f, 5f);
        foreach (var page in Pages)
            page.Zoom = Zoom;
    }

    /// <summary>Turns sync reports on or off; the script is left out of pages loaded while off.</summary>
    public virtual void SetSyncEnabled(bool enabled) => SyncEnabled = enabled;

    /// <summary>Replays a sync event from another screen: a navigation here, the rest by the page's sync script.</summary>
    public virtual void ApplySync(string json)
    {
        var page = ActivePage;
        if (page == null)
            return;

        if (json.Contains("\"nav\"", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("kind", out var kind) && kind.GetString() == "nav" && doc.RootElement.TryGetProperty("url", out var url))
                {
                    var target = url.GetString() ?? string.Empty;
                    if (target.Length > 0 && target != page.Url)
                    {
                        syncedUrl = target;
                        page.Load(target);
                    }

                    return;
                }
            }
            catch (JsonException)
            {
            }
        }

        page.Script("window.__noireSync && window.__noireSync.apply(" + JsonSerializer.Serialize(json) + ");");
    }

    /// <summary>A message from the plugin's app. The default ignores it.</summary>
    public virtual void OnAppMessage(string name, string payload)
    {
    }

    /// <summary>Replaces the texture and lays the pages out again.</summary>
    public virtual void Resize(int width, int height)
    {
        Renderer.Resize(width, height);
        Layout();
        SendTexture();
    }

    /// <summary>Sizes the pages to the texture. The default gives the active page all of it.</summary>
    protected virtual void Layout()
    {
        if (ActivePage is { } page)
        {
            page.Region.Move(0, Renderer.Height);
            page.Resize(Renderer.Width, Renderer.Height);
        }
    }

    // ---- input, in texture pixels

    /// <summary>The cursor moved over the surface.</summary>
    public virtual void MouseMove(int x, int y, CefEventFlags modifiers)
    {
        if (ActivePage is { } page)
            page.Host?.SendMouseMoveEvent(new MouseEvent(x, y - page.Region.Y, modifiers), false);
    }

    /// <summary>The cursor left the surface.</summary>
    public virtual void MouseLeave()
    {
        foreach (var page in Pages)
            page.Host?.SendMouseMoveEvent(new MouseEvent(-1, -1, CefEventFlags.None), true);
    }

    /// <summary>A button went down or up over the surface.</summary>
    public virtual void MouseButton(int x, int y, MouseButtonType button, bool down, int clickCount, CefEventFlags modifiers)
    {
        if (ActivePage is not { } page)
            return;

        if (down)
            page.Host?.SetFocus(true);
        page.Host?.SendMouseClickEvent(new MouseEvent(x, y - page.Region.Y, modifiers), button, !down, Math.Max(1, clickCount));
    }

    /// <summary>The wheel turned over the surface.</summary>
    public virtual void Wheel(int x, int y, int deltaX, int deltaY, CefEventFlags modifiers)
    {
        if (ActivePage is { } page)
            page.Host?.SendMouseWheelEvent(new MouseEvent(x, y - page.Region.Y, modifiers), deltaX, deltaY);
    }

    /// <summary>A key went down or up while the surface has the keyboard.</summary>
    public virtual void Key(int virtualKey, int scanCode, bool down, bool system, CefEventFlags modifiers)
        => ActivePage?.Host?.SendKeyEvent(KeyEvent(virtualKey, scanCode, down, system, modifiers));

    /// <summary>A character was typed while the surface has the keyboard.</summary>
    public virtual void Char(int codePoint, CefEventFlags modifiers)
        => ActivePage?.Host?.SendKeyEvent(CharEvent(codePoint, modifiers));

    /// <summary>The surface gained or lost the keyboard.</summary>
    public virtual void SetFocus(bool focused) => ActivePage?.Host?.SetFocus(focused);

    /// <summary>The key event CEF wants for a raw key.</summary>
    protected static KeyEvent KeyEvent(int virtualKey, int scanCode, bool down, bool system, CefEventFlags modifiers) => new()
    {
        Type = down ? KeyEventType.RawKeyDown : KeyEventType.KeyUp,
        WindowsKeyCode = virtualKey,
        NativeKeyCode = scanCode,
        Modifiers = modifiers,
        IsSystemKey = system,
        FocusOnEditableField = true,
    };

    /// <summary>The key event CEF wants for a typed character.</summary>
    protected static KeyEvent CharEvent(int codePoint, CefEventFlags modifiers) => new()
    {
        Type = KeyEventType.Char,
        WindowsKeyCode = codePoint,
        Modifiers = modifiers,
        FocusOnEditableField = true,
    };

    /// <summary>Paints taken so far.</summary>
    public int Paints => Renderer.Paints;

    /// <summary>The composed pixels, BGRA.</summary>
    public byte[]? ReadBack() => Renderer.ReadBack();

    /// <summary>Disposes the pages, then the texture.</summary>
    public void Dispose()
    {
        if (IsDisposed)
            return;

        IsDisposed = true;
        DisposePages();
        Renderer.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>Disposes every page the surface made.</summary>
    protected abstract void DisposePages();
}
