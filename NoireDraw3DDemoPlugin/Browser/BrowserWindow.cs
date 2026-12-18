using NoireLib.Browser;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Interaction;
using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using NoireLib.Draw3D.Text;
using System;
using System.Numerics;
using System.Text.Json;

namespace NoireDraw3DDemoPlugin.Browser;

// One browser window in the world: a NoireLib screen running the NoireBrowser host, with this app's title bar above
// it. A click on the bar selects the window for the gizmo, a drag on it moves the window in its own plane; its buttons
// lift the screen above the world and close it. Tab and blocking counts come from the host as app messages.
internal sealed class BrowserWindow
{
    private static readonly Vector4 ButtonTint = new(0.72f, 0.74f, 0.78f, 1f);
    private static readonly Vector4 AccentTint = new(0.54f, 0.71f, 0.97f, 1f);

    private readonly SceneNode titleBar;
    private readonly SceneNode globe;
    private readonly SceneNode titleText;
    private readonly SceneNode frontButton;
    private readonly SceneNode closeButton;
    private Vector3 dragStart;

    public BrowserWindow(BrowserSurface surface)
    {
        Surface = surface;
        var width = surface.Size.X;
        var barHeight = BarHeight;
        var barY = BarY;

        titleBar = surface.Node.CreateChild("TitleBar").At(new Vector3(0f, barY, 0f));
        // Opaque, like the screen: only opaque content writes the depth the game's nameplates are hidden by. The rounded
        // corners are geometry, since an opaque material ignores the bitmap's alpha.
        titleBar.SetMesh(RoundedTop(width, barHeight, barHeight * 0.25f), Material.UnlitTextured(BrowserTitleBarArt.Bar) with { Cull = CullMode.None, Blend = BlendMode.Opaque }, keepCpuData: true);
        titleBar.MakeSelectable(static c => c * new Vector4(1.12f, 1.12f, 1.12f, 1f));
        titleBar.SelectionProxy = surface.Node;
        titleBar.Draggable = true;
        titleBar.OnDragStart = _ => dragStart = Surface.Node.LocalPosition;
        titleBar.OnDrag = OnBarDrag;

        // What sits on the bar is translucent, so the draw order is the layer, not the distance: the icons, then the
        // title over them. The globe and the title hang off the screen, not the bar: the title's
        // text is picked by its bounding sphere, which must not reach into the page as a click on the bar.
        var icon = barHeight * 0.58f;
        globe = surface.Node.CreateChild("Globe").At(new Vector3(-width * 0.5f + barHeight * 0.55f, barY, 0.003f));
        globe.SetMesh(Quad(icon, icon), Material.UnlitTextured(BrowserTitleBarArt.Globe) with { Cull = CullMode.None }, keepCpuData: true);
        globe.Tint = new Vector4(0.62f, 0.66f, 0.72f, 1f);
        globe.Layer = 1;

        titleText = surface.Node.CreateChild("Title").At(new Vector3(-width * 0.5f + barHeight * 1.05f, barY, 0.005f));
        titleText.SetText(string.Empty, new WorldTextStyle { Font = TextFont.Sharp, Size = barHeight * 0.5f, Facing = TextFacing.World, Align = TextAlign.Left, Color = new Vector4(0.91f, 0.92f, 0.93f, 1f), OutlineColor = default });
        titleText.Layer = 2;

        var button = barHeight * 0.74f;
        frontButton = titleBar.CreateChild("Front").At(new Vector3(width * 0.5f - barHeight * 1.32f, 0f, 0.003f));
        frontButton.SetMesh(Quad(button, button), Material.UnlitTextured(BrowserTitleBarArt.Front) with { Cull = CullMode.None }, keepCpuData: true);
        frontButton.MakeSelectable(static c => new Vector4(1f, 1f, 1f, c.W));
        frontButton.Selectable = false;
        frontButton.Layer = 1;
        frontButton.OnClick = _ => AboveEverything = !AboveEverything;

        closeButton = titleBar.CreateChild("Close").At(new Vector3(width * 0.5f - barHeight * 0.5f, 0f, 0.003f));
        closeButton.SetMesh(Quad(button, button), Material.UnlitTextured(BrowserTitleBarArt.Close) with { Cull = CullMode.None }, keepCpuData: true);
        closeButton.MakeSelectable(static c => new Vector4(0.98f, 0.36f, 0.36f, c.W));
        closeButton.Selectable = false;
        closeButton.Layer = 1;
        closeButton.OnClick = _ => surface.Dispose();
        ApplyButtonTints();

        surface.TitleChanged += OnTitle;
        surface.Resized += _ => Layout();
        surface.AppMessageReceived += OnAppMessage;

        // Working in the page drops the gizmo, whose handles would sit over it.
        surface.FocusChanged += static s =>
        {
            if (s.HasFocus)
                BrowserApp.Editor?.Selection.Remove(s.Node);
        };
    }

    public BrowserSurface Surface { get; }

    public bool IsDisposed => Surface.IsDisposed;

    public int TabCount { get; private set; } = 1;

    public int ActiveTab { get; private set; }

    // Requests the shields blocked in the active tab.
    public int Blocked { get; private set; }

    public bool AboveEverything
    {
        get => Surface.AboveEverything;
        set
        {
            Surface.AboveEverything = value;
            ApplyButtonTints();
        }
    }

    public void NewTab(string url) => Surface.SendAppMessage(BrowserApp.NewTabMessage, url);

    private float BarHeight => Surface.Size.X * 0.045f;

    private float BarY => Surface.Size.Y * 0.5f + BarHeight * 0.5f;

    private void OnTitle(BrowserSurface surface) => titleText.Text = Fit(surface.Title, 60);

    // The window follows the cursor across the plane it stands in, keeping the point grabbed under the cursor.
    private void OnBarDrag(DragContext context)
    {
        var facing = Vector3.Transform(Vector3.UnitZ, Surface.Node.LocalRotation);
        if (context.TryPlaneDelta(facing, out var delta))
            Surface.Node.LocalPosition = dragStart + delta;
    }

    private void OnAppMessage(BrowserSurface surface, string name, string payload)
    {
        if (name != BrowserApp.StatsMessage)
            return;

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            TabCount = root.GetProperty("tabs").GetInt32();
            ActiveTab = root.GetProperty("active").GetInt32();
            Blocked = root.GetProperty("blocked").GetInt32();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
        {
        }
    }

    // A resize changed the screen's height: the bar follows its top edge.
    private void Layout()
    {
        var barY = BarY;
        titleBar.LocalPosition = titleBar.LocalPosition with { Y = barY };
        globe.LocalPosition = globe.LocalPosition with { Y = barY };
        titleText.LocalPosition = titleText.LocalPosition with { Y = barY };
    }

    private void ApplyButtonTints()
    {
        frontButton.Tint = Surface.AboveEverything ? AccentTint : ButtonTint;
        closeButton.Tint = ButtonTint;
    }

    private static string Fit(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    // A vertical rectangle facing +Z with its top corners rounded, as a fan around its centre; UV (0,0) at the top-left.
    private static MeshData RoundedTop(float width, float height, float radius)
    {
        const int arc = 8;
        float hw = width * 0.5f, hh = height * 0.5f;
        var outline = new System.Collections.Generic.List<Vector2>(2 * arc + 6)
        {
            new(-hw, -hh),
            new(hw, -hh),
        };

        for (var i = 0; i <= arc; i++)
        {
            var a = MathF.PI * 0.5f * i / arc;
            outline.Add(new Vector2(hw - radius + radius * MathF.Cos(a), hh - radius + radius * MathF.Sin(a)));
        }

        for (var i = 0; i <= arc; i++)
        {
            var a = MathF.PI * 0.5f + MathF.PI * 0.5f * i / arc;
            outline.Add(new Vector2(-hw + radius + radius * MathF.Cos(a), hh - radius + radius * MathF.Sin(a)));
        }

        var n = Vector3.UnitZ;
        var white = Vector4.One;
        var vertices = new Vertex3D[outline.Count + 1];
        vertices[0] = new Vertex3D(Vector3.Zero, n, new Vector2(0.5f, 0.5f), white);
        for (var i = 0; i < outline.Count; i++)
        {
            var p = outline[i];
            vertices[i + 1] = new Vertex3D(new Vector3(p.X, p.Y, 0f), n, new Vector2((p.X + hw) / width, (hh - p.Y) / height), white);
        }

        var indices = new ushort[outline.Count * 3];
        for (var i = 0; i < outline.Count; i++)
        {
            indices[i * 3] = 0;
            indices[i * 3 + 1] = (ushort)(1 + (i + 1) % outline.Count);
            indices[i * 3 + 2] = (ushort)(1 + i);
        }

        return new MeshData(vertices, indices);
    }

    // A vertical quad facing +Z, UV (0,0) at its top-left corner.
    private static MeshData Quad(float width, float height)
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
        return new MeshData(vertices, new ushort[] { 0, 2, 1, 0, 3, 2 });
    }
}
