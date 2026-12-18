using NoireLib.Browser.Internal;
using NoireLib.Browser.Shared;
using NoireLib.Draw3D.Assets;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using NoireLib.Draw3D.Text;
using System;
using System.Numerics;

namespace NoireLib.Browser;

/// <summary>A web page on a screen in the world. Created by <see cref="NoireBrowser.Create"/>.</summary>
public sealed class BrowserSurface : IDisposable
{
    private readonly BrowserHostClient client;
    private readonly SceneNode status;
    private GpuTexture? texture;
    private bool muted;
    private float zoom;
    private bool syncEnabled = true;
    private bool aboveEverything;
    private int pixelWidth;
    private int pixelHeight;
    private string lastUrl;
    private string statusText = string.Empty;
    private string restartMessage = string.Empty;

    internal BrowserSurface(int id, BrowserOptions options, BrowserHostClient client)
    {
        Id = id;
        this.client = client;
        Options = options;
        muted = options.Muted;
        zoom = options.Zoom;
        pixelWidth = Math.Clamp(options.PixelWidth, 16, 8192);
        pixelHeight = Math.Clamp(options.PixelHeight, 16, 8192);
        lastUrl = options.Url;
        Url = options.Url;

        var scene = options.Scene ?? Draw3D.NoireDraw3D.MainScene;
        Node = scene.CreateNode(options.Name ?? "Browser").At(options.Position).Rotate(options.Rotation);
        // The quad keeps its vertices: without them a pick falls back to the bounding sphere.
        Node.SetMesh(ScreenMesh(options.Width, Size.Y), BlankMaterial(), keepCpuData: true);
        Node.ClearHoverHighlight();

        // What the screen says while it has no page yet.
        status = Node.CreateChild("Status").At(new Vector3(0f, 0f, 0.005f));
        status.SetText(string.Empty, new WorldTextStyle { Font = TextFont.Sharp, Size = options.Width * 0.035f, Facing = TextFacing.World, Color = new Vector4(0.8f, 0.8f, 0.85f, 1f), OutlineColor = default });
    }

    internal int Id { get; }

    internal BrowserOptions Options { get; }

    /// <summary>The node carrying the screen. Move, turn, parent or follow it like any node; children ride along.</summary>
    public SceneNode Node { get; }

    /// <summary>The screen's size in the world, in metres: the width asked for, the height from the page aspect.</summary>
    public Vector2 Size => new(Options.Width, Options.Width * pixelHeight / pixelWidth);

    /// <summary>The page's address.</summary>
    public string Url { get; private set; }

    /// <summary>The page's title.</summary>
    public string Title { get; private set; } = string.Empty;

    /// <summary>Whether the page is loading.</summary>
    public bool IsLoading { get; private set; }

    /// <summary>Whether <see cref="Back"/> has somewhere to go.</summary>
    public bool CanGoBack { get; private set; }

    /// <summary>Whether <see cref="Forward"/> has somewhere to go.</summary>
    public bool CanGoForward { get; private set; }

    /// <summary>Whether the keyboard goes to the page.</summary>
    public bool HasFocus { get; private set; }

    /// <summary>Whether the cursor is over the screen.</summary>
    public bool IsHovered { get; internal set; }

    /// <summary>The cursor the page asks for under the pointer.</summary>
    public BrowserCursorKind Cursor { get; private set; }

    /// <summary>Whether the surface has a frame to show.</summary>
    public bool HasFrame => texture != null;

    /// <summary>Page width in pixels.</summary>
    public int PixelWidth => pixelWidth;

    /// <summary>Page height in pixels.</summary>
    public int PixelHeight => pixelHeight;

    /// <summary>True once disposed.</summary>
    public bool IsDisposed { get; private set; }

    /// <summary>Gets or sets whether the page's audio is muted.</summary>
    public bool Muted
    {
        get => muted;
        set
        {
            muted = value;
            client.Send(w => new FlagCommand(BrowserCommand.Mute, Id, value).Write(w));
        }
    }

    /// <summary>Gets or sets the page zoom, 1 for none.</summary>
    public float Zoom
    {
        get => zoom;
        set
        {
            zoom = value <= 0f ? 1f : value;
            client.Send(w => new ZoomCommand(Id, zoom).Write(w));
        }
    }

    /// <summary>Gets or sets whether the screen, and every node under <see cref="Node"/> at the time, draws over the world and everyone in it.</summary>
    public bool AboveEverything
    {
        get => aboveEverything;
        set
        {
            if (aboveEverything == value)
                return;

            aboveEverything = value;
            lock (Scene3D.GraphLock)
            {
                if (!Node.Destroyed)
                    ApplyDepth(Node);
            }
        }
    }

    /// <summary>Gets or sets whether the page reports what happens on it through <see cref="SyncEvent"/>. On by default.</summary>
    public bool SyncEnabled
    {
        get => syncEnabled;
        set
        {
            syncEnabled = value;
            client.Send(w => new FlagCommand(BrowserCommand.SyncEnabled, Id, value).Write(w));
        }
    }

    /// <summary>Raised on the framework thread when the title changes.</summary>
    public event Action<BrowserSurface>? TitleChanged;

    /// <summary>Raised on the framework thread when the address changes.</summary>
    public event Action<BrowserSurface>? UrlChanged;

    /// <summary>Raised on the framework thread when loading starts or ends.</summary>
    public event Action<BrowserSurface>? LoadingChanged;

    /// <summary>Raised on the framework thread when the page's renderer died. The page reloads on its own.</summary>
    public event Action<BrowserSurface>? Crashed;

    /// <summary>Raised on the framework thread for each console message: level 0 to 3 (debug, info, warning, error), then the text.</summary>
    public event Action<BrowserSurface, int, string>? ConsoleMessage;

    /// <summary>Raised on the framework thread with a JSON event describing what happened on the page: a navigation, a scroll, a click, typed text, media play, pause or seek, a hash change. Hand it to <see cref="ApplySync"/> on another screen to replay it there.</summary>
    public event Action<BrowserSurface, string>? SyncEvent;

    /// <summary>Raised on the framework thread with a message from a custom host's app: its name, then its payload.</summary>
    public event Action<BrowserSurface, string, string>? AppMessageReceived;

    /// <summary>Raised on the framework thread after <see cref="Resize"/> changed the page size and the screen's height.</summary>
    public event Action<BrowserSurface>? Resized;

    /// <summary>Raised on the framework thread when the page gains or loses the keyboard: a click on it, Escape, a press elsewhere, <see cref="Focus"/>, <see cref="Blur"/>.</summary>
    public event Action<BrowserSurface>? FocusChanged;

    /// <summary>Loads a page. A bare word searches, a host name opens the site.</summary>
    /// <param name="url">The address or the search.</param>
    public void Navigate(string url)
    {
        ArgumentNullException.ThrowIfNull(url);
        lastUrl = url;
        client.Send(w => new TextCommand(BrowserCommand.Navigate, Id, url).Write(w));
    }

    /// <summary>Goes back one page.</summary>
    public void Back() => client.Send(w => new IdCommand(BrowserCommand.Back, Id).Write(w));

    /// <summary>Goes forward one page.</summary>
    public void Forward() => client.Send(w => new IdCommand(BrowserCommand.Forward, Id).Write(w));

    /// <summary>Reloads the page.</summary>
    /// <param name="ignoreCache">Whether every resource is fetched again.</param>
    public void Reload(bool ignoreCache = false) => client.Send(w => new FlagCommand(BrowserCommand.Reload, Id, ignoreCache).Write(w));

    /// <summary>Stops loading.</summary>
    public void Stop() => client.Send(w => new IdCommand(BrowserCommand.Stop, Id).Write(w));

    /// <summary>Changes the page size in pixels. The screen keeps its width in the world and follows the aspect.</summary>
    /// <param name="width">Page width in pixels.</param>
    /// <param name="height">Page height in pixels.</param>
    public void Resize(int width, int height)
    {
        pixelWidth = Math.Clamp(width, 16, 8192);
        pixelHeight = Math.Clamp(height, 16, 8192);
        lock (Scene3D.GraphLock)
        {
            if (Node.Renderer is { } renderer)
                renderer.Mesh = new Mesh(ScreenMesh(Options.Width, Size.Y), keepCpuData: true, Node.Name);
        }

        client.Send(w => new ResizeCommand(Id, pixelWidth, pixelHeight).Write(w));
        Resized?.Invoke(this);
    }

    /// <summary>Gives the page the keyboard, as a click on it does.</summary>
    public void Focus() => BrowserKeyboard.Focus(this);

    /// <summary>Takes the keyboard back, as Escape does.</summary>
    public void Blur() => BrowserKeyboard.Blur(this);

    /// <summary>Runs JavaScript in the page. Nothing comes back.</summary>
    /// <param name="javascript">The script.</param>
    public void ExecuteScript(string javascript)
    {
        ArgumentNullException.ThrowIfNull(javascript);
        client.Send(w => new TextCommand(BrowserCommand.Script, Id, javascript).Write(w));
    }

    /// <summary>Replays a JSON event from another screen's <see cref="SyncEvent"/> on this page.</summary>
    /// <param name="json">The event as received.</param>
    public void ApplySync(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        client.Send(w => new TextCommand(BrowserCommand.ApplySync, Id, json).Write(w));
    }

    /// <summary>Sends a message to a custom host's app, which gives the name and payload their meaning. The default host ignores it.</summary>
    /// <param name="name">What the message is.</param>
    /// <param name="payload">Its content, often JSON.</param>
    public void SendAppMessage(string name, string payload = "")
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(payload);
        client.Send(w => new AppMessageCommand(Id, name, payload).Write(w));
    }

    // The create command for this surface, first and again after a host restart.
    internal CreateCommand CreateCommand() => new(Id, pixelWidth, pixelHeight, lastUrl, muted, zoom, Options.Incognito);

    // After a host (re)start: the settings the create command does not carry.
    internal void SendSettings()
    {
        if (!syncEnabled)
            client.Send(w => new FlagCommand(BrowserCommand.SyncEnabled, Id, false).Write(w));
    }

    // Framework thread, from the keyboard owner.
    internal void SetFocus(bool focused)
    {
        if (HasFocus == focused)
            return;

        HasFocus = focused;
        if (!IsDisposed)
            client.Send(w => new FlagCommand(BrowserCommand.Focus, Id, focused).Write(w));
        FocusChanged?.Invoke(this);
    }

    internal void SendPointer(Action<System.IO.BinaryWriter> write) => client.Send(write);

    // Framework thread.
    internal void OnTexture(long handle, int width, int height)
    {
        if (handle != 0)
            restartMessage = string.Empty;
        var old = texture;
        texture = handle != 0 ? ExternalTexture.FromSharedHandle((nint)handle, ntHandle: false) : null;
        lock (Scene3D.GraphLock)
        {
            if (!Node.Destroyed && Node.Renderer is { } renderer)
                renderer.Material = ScreenMaterial();
        }

        old?.Dispose();
    }

    internal void OnTitle(string title)
    {
        Title = title;
        TitleChanged?.Invoke(this);
    }

    internal void OnSync(string json) => SyncEvent?.Invoke(this, json);

    internal void OnAppMessage(string name, string payload) => AppMessageReceived?.Invoke(this, name, payload);

    // Under the graph lock: the node, its text and every child follow the lift state.
    private void ApplyDepth(SceneNode node)
    {
        if (node.Renderer is { } renderer)
            renderer.Material = renderer.Material with { Depth = aboveEverything ? DepthMode.Ignore : DepthMode.TestOnly };
        if (node.Text != null)
            node.TextStyle = node.TextStyle with { Occluded = !aboveEverything };
        foreach (var child in node.Children.ToArray())
            ApplyDepth(child);
    }

    private Material ScreenMaterial() => (texture != null ? Material.UnlitTextured(texture) with { Cull = CullMode.None, Blend = BlendMode.Opaque } : BlankMaterial()) with { Depth = aboveEverything ? DepthMode.Ignore : DepthMode.TestOnly };

    // Framework thread, every tick: what the screen says while it shows no page.
    internal void UpdateStatus(BrowserHostState host, double downloadProgress)
    {
        var restarting = restartMessage.Length > 0 && host is BrowserHostState.Running or BrowserHostState.Starting;
        var text = HasFrame ? string.Empty : restarting ? restartMessage : host switch
        {
            BrowserHostState.Missing => "The browser host is not installed.",
            BrowserHostState.Downloading => $"Downloading the browser… {downloadProgress:P0}",
            BrowserHostState.Crashed => "The browser stopped. Restarting…",
            BrowserHostState.Running => "Opening the page…",
            _ => "Starting the browser…",
        };

        if (text == statusText)
            return;

        statusText = text;
        status.Text = text;
        status.Visible = text.Length > 0;
    }

    internal void OnUrl(string url)
    {
        Url = url;
        lastUrl = url;
        UrlChanged?.Invoke(this);
    }

    internal void OnLoading(bool loading, bool canGoBack, bool canGoForward)
    {
        IsLoading = loading;
        CanGoBack = canGoBack;
        CanGoForward = canGoForward;
        LoadingChanged?.Invoke(this);
    }

    internal void OnCursor(BrowserCursor cursor) => Cursor = (BrowserCursorKind)cursor;

    internal void OnConsole(string text)
    {
        if (text.Length == 0)
            return;

        var level = text[0] - '0';
        ConsoleMessage?.Invoke(this, Math.Clamp(level, 0, 3), text[1..]);
    }

    internal void OnCrashed()
    {
        Crashed?.Invoke(this);
        Reload();
    }

    // The host went away: the frame stays on screen until the host is back and paints again.
    internal void OnHostLost()
    {
        IsLoading = false;
    }

    // A restart on purpose: the old frame goes, the host's message shows until the next host sends a texture.
    internal void OnHostRestarting(string message)
    {
        restartMessage = message;
        OnTexture(0, 0, 0);
    }

    // Opaque: the screen writes the layer's depth, so nameplates and effects behind it stay behind it.
    private static Material BlankMaterial() => Material.Unlit(new Vector4(0.06f, 0.06f, 0.07f, 1f)) with { Cull = CullMode.None, Blend = BlendMode.Opaque };

    // A vertical quad in the node's XY plane, its page facing +Z, its top-left pixel at the top-left corner.
    internal static MeshData ScreenMesh(float width, float height)
    {
        float hw = width * 0.5f, hh = height * 0.5f;
        var n = Vector3.UnitZ;
        var white = Vector4.One;
        var vertices = new[]
        {
            new Vertex3D(new Vector3(-hw, hh, 0f), n, new Vector2(0f, 0f), white),
            new Vertex3D(new Vector3(hw, hh, 0f), n, new Vector2(1f, 0f), white),
            new Vertex3D(new Vector3(hw, -hh, 0f), n, new Vector2(1f, 1f), white),
            new Vertex3D(new Vector3(-hw, -hh, 0f), n, new Vector2(0f, 1f), white),
        };
        var indices = new ushort[] { 0, 2, 1, 0, 3, 2 };
        return new MeshData(vertices, indices);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (IsDisposed)
            return;

        IsDisposed = true;
        BrowserKeyboard.Blur(this);
        NoireBrowser.Remove(this);
        client.Send(w => new IdCommand(BrowserCommand.Close, Id).Write(w));
        Node.Destroy();
        texture?.Dispose();
        texture = null;
    }
}
