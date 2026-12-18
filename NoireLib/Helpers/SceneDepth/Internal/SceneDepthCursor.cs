using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using System;
using System.Numerics;
using System.Runtime.Versioning;
using TerraFX.Interop.Windows;
using Device = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;
using Win32 = TerraFX.Interop.Windows.Windows;

namespace NoireLib.Helpers;

internal readonly record struct SceneDepthPointer(nint Window, uint Dpi, int OriginX, int OriginY,
    int ScreenX, int ScreenY, int X, int Y, int Width, int Height);

internal static unsafe class SceneDepthCursor
{
    private const uint CursorShowing = 1;
    private const int ExtendedWindowStyle = -20;
    private const int MirroredLayout = 0x00400000;

    internal static bool TrySample(nint hwnd, out SceneDepthPointer pointer)
    {
        pointer = default;
        if (hwnd == 0 || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) || !NoireService.IsInitialized()
            || WindowHelper.GetGameWindowHandle() != hwnd || WindowHelper.GetForegroundWindow() != hwnd)
            return false;

        var window = (HWND)hwnd;
        if (!Win32.IsWindowVisible(window) || Win32.IsIconic(window)
            || (Win32.GetWindowLongW(window, ExtendedWindowStyle) & MirroredLayout) != 0
            || !PerMonitorAware(Win32.GetThreadDpiAwarenessContext())
            || !PerMonitorAware(Win32.GetWindowDpiAwarenessContext(window)))
            return false;

        var dpi = Win32.GetDpiForWindow(window);
        var info = new CURSORINFO { cbSize = (uint)sizeof(CURSORINFO) };
        POINT physical;
        RECT rect;
        if (dpi == 0 || !Win32.GetCursorInfo(&info) || info.flags != CursorShowing || info.hCursor == default(HCURSOR)
            || !Win32.GetPhysicalCursorPos(&physical) || !Same(physical, info.ptScreenPos)
            || Win32.WindowFromPhysicalPoint(physical) != window || !Win32.GetClientRect(window, &rect)
            || rect.left != 0 || rect.top != 0 || rect.right <= 0 || rect.bottom <= 0)
            return false;

        // A DPI-scaled client rectangle cannot be indexed directly into the depth texture.
        var origin = new POINT();
        var corner = new POINT { x = rect.right, y = rect.bottom };
        if (!Win32.ClientToScreen(window, &origin) || !Win32.ClientToScreen(window, &corner)
            || (long)corner.x - origin.x != rect.right || (long)corner.y - origin.y != rect.bottom)
            return false;

        var client = physical;
        if (!Win32.ScreenToClient(window, &client) || (long)physical.x - origin.x != client.x
            || (long)physical.y - origin.y != client.y || (uint)client.x >= (uint)rect.right
            || (uint)client.y >= (uint)rect.bottom)
            return false;

        var roundTrip = client;
        POINT last;
        if (!Win32.ClientToScreen(window, &roundTrip) || !Same(physical, roundTrip)
            || !Win32.GetPhysicalCursorPos(&last) || !Same(physical, last) || WindowHelper.GetForegroundWindow() != hwnd)
            return false;

        pointer = new(hwnd, dpi, origin.x, origin.y, physical.x, physical.y, client.x, client.y, rect.right, rect.bottom);
        return true;
    }

    internal static bool TryMap(nint hwnd, in SceneDepthPointer initial, in SceneDepthExtent extent, out int x, out int y)
    {
        x = y = -1;
        if (hwnd == 0 || initial.Window != hwnd || !NoireService.IsInitialized() || !ImGuiHelpers.IsImGuiInitialized)
            return false;

        var device = Device.Instance();
        if (device == null)
            return false;

        var viewport = ImGuiHelpers.MainViewport;
        var origin = viewport.Pos;
        var mouse = ImGui.GetMousePos();
        var size = viewport.Size;
        var scale = ImGui.GetIO().DisplayFramebufferScale;
        var deviceSize = new Vector2(device->Width, device->Height);
        return TrySample(hwnd, out var current)
            && TryMatch(initial, current, extent, origin, mouse, size, deviceSize, scale, out x, out y);
    }

    internal static bool TryMatch(in SceneDepthPointer initial, in SceneDepthPointer current, in SceneDepthExtent extent,
        Vector2 viewportOrigin, Vector2 mouse, Vector2 viewportSize, Vector2 deviceSize, Vector2 scale, out int x, out int y)
    {
        x = y = -1;
        var w = current.Width;
        var h = current.Height;
        if (initial != current || current.Window == 0 || current.Dpi == 0 || w is <= 0 or > 16384 || h is <= 0 or > 16384
            || (uint)current.X >= (uint)w || (uint)current.Y >= (uint)h
            || (long)current.ScreenX - current.OriginX != current.X || (long)current.ScreenY - current.OriginY != current.Y
            || extent.ActiveWidth != w || extent.AllocatedWidth != w || extent.BackWidth != w || extent.ClientWidth != w
            || extent.ActiveHeight != h || extent.AllocatedHeight != h || extent.BackHeight != h || extent.ClientHeight != h
            || viewportSize != new Vector2(w, h) || deviceSize != viewportSize || scale != Vector2.One)
            return false;

        // ImGui uses absolute desktop coordinates only when multi-viewport support is enabled.
        var local = mouse - viewportOrigin;
        if (MathF.Floor(local.X) != current.X || MathF.Floor(local.Y) != current.Y)
            return false;

        x = current.X;
        y = current.Y;
        return true;
    }

    [SupportedOSPlatform("windows10.0.14393")]
    private static bool PerMonitorAware(DPI_AWARENESS_CONTEXT context)
        => Win32.GetAwarenessFromDpiAwarenessContext(context) == DPI_AWARENESS.DPI_AWARENESS_PER_MONITOR_AWARE;

    private static bool Same(POINT a, POINT b) => a.x == b.x && a.y == b.y;
}
