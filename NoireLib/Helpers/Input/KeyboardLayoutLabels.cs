using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace NoireLib.Helpers;

internal static class KeyboardLayoutLabels
{
    private const string LayoutThrottleKey = "NoireLib.KeyboardLayoutLabels";
    private const uint VkToChar = 2;
    private const uint VkToExtendedScan = 4;
    private static readonly TimeSpan LayoutInterval = TimeSpan.FromMilliseconds(500);
    private static readonly Action PollLayout = RefreshLayout;
    private static readonly Dictionary<int, string> Cache = [];
    private static readonly object CacheLock = new();
    private static nint layout;
    private static nint window;
    private static uint windowThread;
    private static int revision;

    internal static int Revision
    {
        get
        {
            ThrottleHelper.Throttle(LayoutThrottleKey, LayoutInterval, PollLayout);
            return Volatile.Read(ref revision);
        }
    }

    internal static string Name(int vkCode, nint requestedLayout)
    {
        if (requestedLayout != nint.Zero)
            return Format(vkCode, requestedLayout);

        ThrottleHelper.Throttle(LayoutThrottleKey, LayoutInterval, PollLayout);
        lock (CacheLock)
        {
            if (!Cache.TryGetValue(vkCode, out var label))
            {
                label = Format(vkCode, layout);
                Cache.Add(vkCode, label);
            }

            return label;
        }
    }

    private static void RefreshLayout()
    {
        var handle = NoireService.IsInitialized() ? WindowHelper.GetGameWindowHandle() : nint.Zero;
        lock (CacheLock)
        {
            if (handle != window)
            {
                window = handle;
                windowThread = handle == nint.Zero ? 0 : GetWindowThreadProcessId(handle, nint.Zero);
            }

            var active = GetKeyboardLayout(windowThread);
            if (active == layout)
                return;

            layout = active;
            Cache.Clear();
            Interlocked.Increment(ref revision);
        }
    }

    private static string Format(int vkCode, nint keyboardLayout)
        => NumberPad(vkCode)
           ?? Printable(MapVirtualKeyEx((uint)vkCode, VkToChar, keyboardLayout))
           ?? ReadPlatformName(vkCode, keyboardLayout)
           ?? Fallback(vkCode, KeybindsHelper.GetKeyName(vkCode));

    private static unsafe string? ReadPlatformName(int vkCode, nint keyboardLayout)
    {
        // GetKeyNameText uses the calling thread's layout.
        if (keyboardLayout != GetKeyboardLayout(0))
            return null;

        var scan = MapVirtualKeyEx((uint)vkCode, VkToExtendedScan, keyboardLayout);
        if (scan == 0)
            return null;

        var keyData = (int)(scan & 0xFF) << 16;
        if ((scan & 0xFF00) != 0)
            keyData |= 1 << 24;

        var buffer = stackalloc char[64];
        var length = GetKeyNameText(keyData, buffer, 64);
        return length > 0 ? new string(buffer, 0, length) : null;
    }

    internal static string? NumberPad(int vkCode) => vkCode switch
    {
        >= 0x60 and <= 0x69 => $"Num {vkCode - 0x60}",
        0x6A => "Num *",
        0x6B => "Num +",
        0x6C => "Num Separator",
        0x6D => "Num -",
        0x6E => "Num Decimal",
        0x6F => "Num /",
        _ => null,
    };

    internal static string? Printable(uint mapped)
    {
        var character = (char)(mapped & 0xFFFF);
        return char.IsControl(character) || char.IsWhiteSpace(character) || char.IsSurrogate(character)
            ? null
            : character.ToString();
    }

    internal static string Fallback(int vkCode, string name) => vkCode switch
    {
        0x08 => "Backspace",
        0x09 => "Tab",
        0x0D => "Enter",
        0x1B => "Esc",
        0x20 => "Space",
        _ when name.StartsWith("OEM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("VK_", StringComparison.OrdinalIgnoreCase)
            => $"Key 0x{vkCode:X2}",
        _ => name,
    };

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint windowHandle, nint processId);

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint threadId);

    [DllImport("user32.dll", EntryPoint = "MapVirtualKeyExW")]
    private static extern uint MapVirtualKeyEx(uint key, uint mapType, nint keyboardLayout);

    [DllImport("user32.dll", EntryPoint = "GetKeyNameTextW")]
    private static extern unsafe int GetKeyNameText(int keyData, char* text, int length);
}