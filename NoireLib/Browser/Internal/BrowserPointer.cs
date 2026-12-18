using Dalamud.Bindings.ImGui;
using NoireLib.Browser.Shared;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Interaction;
using NoireLib.Draw3D.Scene;
using System;
using System.Numerics;

namespace NoireLib.Browser.Internal;

// The game cursor over a screen. Hit-tests every surface's quad, turns the hit into page pixels, and forwards
// moves, buttons and the wheel. A screen without the keyboard only takes a click, which gives it the keyboard; a
// drag over it moves the camera as anywhere else. With the keyboard, a drag on the page is a held button.
internal sealed class BrowserPointer : IInputOnlyInteractor
{
    private static BrowserPointer? instance;

    private BrowserSurface? hovered;
    private Vector2 hoveredPixel;
    private bool dragging;
    private double lastClickTime;
    private Vector2 lastClickPixel;
    private int clickCount;

    public static void Ensure()
    {
        if (instance != null || !NoireService.IsInitialized())
            return;

        instance = new BrowserPointer();
        NoireInteract.RegisterInteractor(instance);
    }

    public static void Cleanup()
    {
        if (instance == null)
            return;

        NoireInteract.UnregisterInteractor(instance);
        instance = null;
        BrowserKeyboard.Cleanup();
    }

    public int Priority => 1;

    public bool Active => NoireBrowser.Surfaces.Count > 0;

    public bool OccludesBehindObstacles(object token) => true;

    public bool HitTest(Vector3 rayOrigin, Vector3 rayDirection, Vector2 screen, in FrameContext frame, out object token, out float distance, out Vector3 hitPoint)
    {
        token = null!;
        distance = float.MaxValue;
        hitPoint = default;
        BrowserSurface? best = null;
        var bestPixel = Vector2.Zero;

        foreach (var surface in NoireBrowser.Surfaces)
        {
            if (surface.IsDisposed || !TryHit(surface, rayOrigin, rayDirection, out var t, out var pixel) || t >= distance)
                continue;

            distance = t;
            best = surface;
            bestPixel = pixel;
        }

        if (best == null)
            return false;

        // A Draw3D object standing in front of the screen takes the cursor.
        if (NoireDraw3D.TryPickNearest(screen, out var nearer, n => !ReferenceEquals(n, best.Node) && n.ResolveInteractionOwner() != null, distance))
            return false;

        token = best;
        hitPoint = rayOrigin + rayDirection * distance;
        hoveredPixel = bestPixel;
        return true;
    }

    // The ray against the node's XY plane, in the node's own space, to page pixels.
    internal static bool TryHit(BrowserSurface surface, Vector3 rayOrigin, Vector3 rayDirection, out float distance, out Vector2 pixel)
        => TryHitPlane(surface.Node.WorldMatrix, rayOrigin, rayDirection, surface.Options.Width, surface.PixelWidth, surface.PixelHeight, inside: true, out distance, out pixel);

    // With inside off, a ray past the screen's edge still gives a point: a drag continues past it.
    internal static bool TryHitPlane(in Matrix4x4 world, Vector3 rayOrigin, Vector3 rayDirection, float width, int pixelWidth, int pixelHeight, bool inside, out float distance, out Vector2 pixel)
    {
        distance = 0f;
        pixel = default;
        if (!Matrix4x4.Invert(world, out var toLocal))
            return false;

        var origin = Vector3.Transform(rayOrigin, toLocal);
        var direction = Vector3.TransformNormal(rayDirection, toLocal);
        if (MathF.Abs(direction.Z) < 1e-8f)
            return false;

        var t = -origin.Z / direction.Z;
        if (t <= 0f)
            return false;

        var local = origin + direction * t;
        var height = width * pixelHeight / pixelWidth;
        var hw = width * 0.5f;
        var hh = height * 0.5f;
        if (inside && (local.X < -hw || local.X > hw || local.Y < -hh || local.Y > hh))
            return false;

        var worldPoint = Vector3.Transform(local, world);
        distance = Vector3.Distance(rayOrigin, worldPoint);
        pixel = new Vector2((local.X + hw) / width * pixelWidth, (hh - local.Y) / height * pixelHeight);
        return true;
    }

    public bool OwnsToken(object token) => token is BrowserSurface;

    public bool IsDraggable(object token) => token is BrowserSurface { HasFocus: true };

    public void OnHoverEnter(object token)
    {
        if (token is not BrowserSurface surface)
            return;

        hovered = surface;
        surface.IsHovered = true;
    }

    public void OnHoverExit(object token)
    {
        if (token is not BrowserSurface surface)
            return;

        surface.IsHovered = false;
        if (ReferenceEquals(hovered, surface))
            hovered = null;
        if (!surface.IsDisposed)
            surface.SendPointer(w => new IdCommand(BrowserCommand.MouseLeave, surface.Id).Write(w));
    }

    public void OnClick(object token, MouseButton button)
    {
        if (token is not BrowserSurface surface || surface.IsDisposed)
            return;

        // The first click on a screen only gives it the keyboard, as a click on a window does.
        if (!surface.HasFocus)
        {
            BrowserKeyboard.Focus(surface);
            return;
        }

        var pixel = hoveredPixel;
        var mapped = Map(button);
        var now = ImGui.GetTime();
        clickCount = now - lastClickTime < 0.4 && Vector2.Distance(pixel, lastClickPixel) < 6f ? Math.Min(clickCount + 1, 3) : 1;
        lastClickTime = now;
        lastClickPixel = pixel;

        var modifiers = Modifiers();
        var count = clickCount;
        surface.SendPointer(w => new MouseButtonCommand(surface.Id, (int)pixel.X, (int)pixel.Y, mapped, true, count, modifiers).Write(w));
        surface.SendPointer(w => new MouseButtonCommand(surface.Id, (int)pixel.X, (int)pixel.Y, mapped, false, count, modifiers).Write(w));
    }

    public void OnDragStart(object token, DragContext context)
    {
        if (token is not BrowserSurface surface || surface.IsDisposed || !surface.HasFocus)
            return;

        if (!TryHit(surface, context.PressRayOrigin, context.PressRayDirection, out _, out var pixel))
            pixel = hoveredPixel;

        dragging = true;
        var mapped = Map(context.Button);
        var modifiers = Modifiers();
        surface.SendPointer(w => new MouseButtonCommand(surface.Id, (int)pixel.X, (int)pixel.Y, mapped, true, 1, modifiers).Write(w));
    }

    public void OnDrag(object token, DragContext context)
    {
        if (token is not BrowserSurface surface || surface.IsDisposed)
            return;

        // Off the quad, the plane still gives a point: the page sees the drag continue past its edge.
        if (!TryHitPlane(surface.Node.WorldMatrix, context.RayOrigin, context.RayDirection, surface.Options.Width, surface.PixelWidth, surface.PixelHeight, inside: false, out _, out var pixel))
            return;

        var modifiers = Modifiers() | Held(context.Button);
        surface.SendPointer(w => new MouseMoveCommand(surface.Id, (int)pixel.X, (int)pixel.Y, modifiers).Write(w));
    }

    public void OnDragEnd(object token, DragContext context)
    {
        var wasDragging = dragging;
        dragging = false;
        if (!wasDragging || token is not BrowserSurface surface || surface.IsDisposed)
            return;

        if (!TryHitPlane(surface.Node.WorldMatrix, context.RayOrigin, context.RayDirection, surface.Options.Width, surface.PixelWidth, surface.PixelHeight, inside: false, out _, out var pixel))
            pixel = hoveredPixel;

        var mapped = Map(context.Button);
        var modifiers = Modifiers();
        surface.SendPointer(w => new MouseButtonCommand(surface.Id, (int)pixel.X, (int)pixel.Y, mapped, false, 1, modifiers).Write(w));
    }

    // Every frame, on the UI thread: the hover move, the wheel, the cursor, and the keyboard for the focused page.
    public void Draw(in FrameContext frame, object? hoveredToken)
    {
        var surface = hoveredToken as BrowserSurface;
        if (surface != null && !surface.IsDisposed && surface.HasFocus)
        {
            NoireInteract.RequestCapture();
            if (!dragging)
            {
                var pixel = hoveredPixel;
                var modifiers = Modifiers();
                surface.SendPointer(w => new MouseMoveCommand(surface.Id, (int)pixel.X, (int)pixel.Y, modifiers).Write(w));
            }

            var io = ImGui.GetIO();
            var wheelY = io.MouseWheel;
            var wheelX = io.MouseWheelH;
            if (wheelY != 0f || wheelX != 0f)
            {
                var pixel = hoveredPixel;
                var modifiers = Modifiers();
                surface.SendPointer(w => new WheelCommand(surface.Id, (int)pixel.X, (int)pixel.Y, (int)(wheelX * 120f), (int)(wheelY * 120f), modifiers).Write(w));
            }

            ImGui.SetMouseCursor(surface.Cursor switch
            {
                BrowserCursorKind.Text => ImGuiMouseCursor.TextInput,
                BrowserCursorKind.Hand => ImGuiMouseCursor.Hand,
                BrowserCursorKind.ResizeNS => ImGuiMouseCursor.ResizeNs,
                BrowserCursorKind.ResizeEW => ImGuiMouseCursor.ResizeEw,
                BrowserCursorKind.ResizeNESW => ImGuiMouseCursor.ResizeNesw,
                BrowserCursorKind.ResizeNWSE => ImGuiMouseCursor.ResizeNwse,
                BrowserCursorKind.Move => ImGuiMouseCursor.ResizeAll,
                BrowserCursorKind.NotAllowed => ImGuiMouseCursor.NotAllowed,
                _ => ImGuiMouseCursor.Arrow,
            });
        }

        BrowserKeyboard.Update(surface);
    }

    private static BrowserMouseButton Map(MouseButton button) => button switch
    {
        MouseButton.Right => BrowserMouseButton.Right,
        MouseButton.Middle => BrowserMouseButton.Middle,
        _ => BrowserMouseButton.Left,
    };

    private static BrowserModifiers Held(MouseButton button) => button switch
    {
        MouseButton.Right => BrowserModifiers.RightButton,
        MouseButton.Middle => BrowserModifiers.MiddleButton,
        _ => BrowserModifiers.LeftButton,
    };

    internal static BrowserModifiers Modifiers()
    {
        var io = ImGui.GetIO();
        var modifiers = BrowserModifiers.None;
        if (io.KeyShift)
            modifiers |= BrowserModifiers.Shift;
        if (io.KeyCtrl)
            modifiers |= BrowserModifiers.Control;
        if (io.KeyAlt)
            modifiers |= BrowserModifiers.Alt;
        return modifiers;
    }
}
