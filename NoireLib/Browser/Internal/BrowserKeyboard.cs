using Dalamud.Bindings.ImGui;
using NoireLib.Browser.Shared;
using NoireLib.Helpers;
using System;

namespace NoireLib.Browser.Internal;

// The keyboard of the focused page. Dalamud hands the game's keys to ImGui, and keeps them from the game, exactly
// while ImGui wants text input, so the flag is raised every frame a page has focus. Characters come out of ImGui's
// input queue, keys out of its key state. Nothing is drawn.
internal static class BrowserKeyboard
{
    private const int VkLButton = 0x01, VkRButton = 0x02, VkMButton = 0x04;

    private static BrowserSurface? focused;
    private static bool escapeWasDown;
    private static bool buttonWasDown;

    // ImGui's named keys and the Windows virtual keys pages expect.
    private static readonly (ImGuiKey Key, int VirtualKey)[] Keys =
    [
        (ImGuiKey.Tab, 0x09), (ImGuiKey.LeftArrow, 0x25), (ImGuiKey.RightArrow, 0x27), (ImGuiKey.UpArrow, 0x26), (ImGuiKey.DownArrow, 0x28),
        (ImGuiKey.PageUp, 0x21), (ImGuiKey.PageDown, 0x22), (ImGuiKey.Home, 0x24), (ImGuiKey.End, 0x23), (ImGuiKey.Insert, 0x2D),
        (ImGuiKey.Delete, 0x2E), (ImGuiKey.Backspace, 0x08), (ImGuiKey.Space, 0x20), (ImGuiKey.Enter, 0x0D), (ImGuiKey.KeypadEnter, 0x0D),
        (ImGuiKey.LeftCtrl, 0x11), (ImGuiKey.LeftShift, 0x10), (ImGuiKey.LeftAlt, 0x12), (ImGuiKey.RightCtrl, 0x11), (ImGuiKey.RightShift, 0x10), (ImGuiKey.RightAlt, 0x12),
        (ImGuiKey.Key0, 0x30), (ImGuiKey.Key1, 0x31), (ImGuiKey.Key2, 0x32), (ImGuiKey.Key3, 0x33), (ImGuiKey.Key4, 0x34),
        (ImGuiKey.Key5, 0x35), (ImGuiKey.Key6, 0x36), (ImGuiKey.Key7, 0x37), (ImGuiKey.Key8, 0x38), (ImGuiKey.Key9, 0x39),
        (ImGuiKey.A, 0x41), (ImGuiKey.B, 0x42), (ImGuiKey.C, 0x43), (ImGuiKey.D, 0x44), (ImGuiKey.E, 0x45), (ImGuiKey.F, 0x46),
        (ImGuiKey.G, 0x47), (ImGuiKey.H, 0x48), (ImGuiKey.I, 0x49), (ImGuiKey.J, 0x4A), (ImGuiKey.K, 0x4B), (ImGuiKey.L, 0x4C),
        (ImGuiKey.M, 0x4D), (ImGuiKey.N, 0x4E), (ImGuiKey.O, 0x4F), (ImGuiKey.P, 0x50), (ImGuiKey.Q, 0x51), (ImGuiKey.R, 0x52),
        (ImGuiKey.S, 0x53), (ImGuiKey.T, 0x54), (ImGuiKey.U, 0x55), (ImGuiKey.V, 0x56), (ImGuiKey.W, 0x57), (ImGuiKey.X, 0x58),
        (ImGuiKey.Y, 0x59), (ImGuiKey.Z, 0x5A),
        (ImGuiKey.F1, 0x70), (ImGuiKey.F2, 0x71), (ImGuiKey.F3, 0x72), (ImGuiKey.F4, 0x73), (ImGuiKey.F5, 0x74), (ImGuiKey.F6, 0x75),
        (ImGuiKey.F7, 0x76), (ImGuiKey.F8, 0x77), (ImGuiKey.F9, 0x78), (ImGuiKey.F10, 0x79), (ImGuiKey.F11, 0x7A), (ImGuiKey.F12, 0x7B),
        (ImGuiKey.Apostrophe, 0xDE), (ImGuiKey.Comma, 0xBC), (ImGuiKey.Minus, 0xBD), (ImGuiKey.Period, 0xBE), (ImGuiKey.Slash, 0xBF),
        (ImGuiKey.Semicolon, 0xBA), (ImGuiKey.Equal, 0xBB), (ImGuiKey.LeftBracket, 0xDB), (ImGuiKey.Backslash, 0xDC), (ImGuiKey.RightBracket, 0xDD),
        (ImGuiKey.GraveAccent, 0xC0), (ImGuiKey.CapsLock, 0x14), (ImGuiKey.ScrollLock, 0x91), (ImGuiKey.NumLock, 0x90), (ImGuiKey.PrintScreen, 0x2C), (ImGuiKey.Pause, 0x13),
        (ImGuiKey.Keypad0, 0x60), (ImGuiKey.Keypad1, 0x61), (ImGuiKey.Keypad2, 0x62), (ImGuiKey.Keypad3, 0x63), (ImGuiKey.Keypad4, 0x64),
        (ImGuiKey.Keypad5, 0x65), (ImGuiKey.Keypad6, 0x66), (ImGuiKey.Keypad7, 0x67), (ImGuiKey.Keypad8, 0x68), (ImGuiKey.Keypad9, 0x69),
        (ImGuiKey.KeypadDecimal, 0x6E), (ImGuiKey.KeypadDivide, 0x6F), (ImGuiKey.KeypadMultiply, 0x6A), (ImGuiKey.KeypadSubtract, 0x6D), (ImGuiKey.KeypadAdd, 0x6B),
    ];

    public static BrowserSurface? Focused => focused;

    public static void Focus(BrowserSurface surface)
    {
        if (ReferenceEquals(focused, surface))
            return;

        Blur(focused);
        focused = surface;
        surface.SetFocus(true);
    }

    public static void Blur(BrowserSurface? surface)
    {
        if (surface == null || !ReferenceEquals(focused, surface))
            return;

        focused = null;
        surface.SetFocus(false);
    }

    public static void Cleanup()
    {
        var current = focused;
        focused = null;
        current?.SetFocus(false);
    }

    // Once per frame inside the ImGui frame, with the surface under the cursor.
    public static void Update(BrowserSurface? hovered)
    {
        var surface = focused;
        if (surface == null)
            return;

        if (surface.IsDisposed)
        {
            focused = null;
            return;
        }

        // A press anywhere else, or Escape, hands the keyboard back. The game may take the press before ImGui
        // sees it, so the buttons are read from the system, not from ImGui.
        var buttonDown = KeybindsHelper.IsAsyncKeyDown(VkLButton) || KeybindsHelper.IsAsyncKeyDown(VkRButton) || KeybindsHelper.IsAsyncKeyDown(VkMButton);
        var pressed = buttonDown && !buttonWasDown;
        buttonWasDown = buttonDown;
        var clickedAway = pressed && !ReferenceEquals(hovered, surface) && WindowHelper.IsGameWindowFocused();
        var escapeDown = KeybindsHelper.IsAsyncKeyDown(KeybindsHelper.VkEscape);
        var escapePressed = escapeDown && !escapeWasDown;
        escapeWasDown = escapeDown;
        if (clickedAway || escapePressed)
        {
            Blur(surface);
            return;
        }

        var io = ImGui.GetIO();
        io.WantTextInput = true;
        if (!WindowHelper.IsGameWindowFocused())
            return;

        var modifiers = BrowserPointer.Modifiers();
        foreach (var (key, vk) in Keys)
        {
            if (ImGui.IsKeyPressed(key, true))
            {
                var code = vk;
                surface.SendPointer(w => new KeyCommand(surface.Id, code, 0, true, false, modifiers).Write(w));
            }
            else if (ImGui.IsKeyReleased(key))
            {
                var code = vk;
                surface.SendPointer(w => new KeyCommand(surface.Id, code, 0, false, false, modifiers).Write(w));
            }
        }

        var chars = io.InputQueueCharacters;
        for (var i = 0; i < chars.Size; i++)
        {
            int codePoint = chars[i];
            if (codePoint < 32 && codePoint != 9 && codePoint != 13)
                continue;

            surface.SendPointer(w => new CharCommand(surface.Id, codePoint, modifiers).Write(w));
        }
    }
}
