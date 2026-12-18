using System;
using System.IO;
using System.Text;

namespace NoireLib.Browser.Shared;

// Compiled into NoireLib and into NoireLib.BrowserHost. Neither references the other; this file is the contract.
// Every message is one frame on the pipe: an int32 payload length, then the payload, whose first byte is the type.

internal enum BrowserCommand : byte
{
    Hello = 1,
    Create = 2,
    Close = 3,
    Navigate = 4,
    Back = 5,
    Forward = 6,
    Reload = 7,
    Stop = 8,
    Resize = 9,
    MouseMove = 10,
    MouseButton = 11,
    MouseLeave = 12,
    Wheel = 13,
    Key = 14,
    Char = 15,
    Focus = 16,
    Mute = 17,
    Zoom = 18,
    Script = 20,
    Shutdown = 21,
    ApplySync = 23,
    SyncEnabled = 24,
    AppMessage = 25,
}

internal enum BrowserEvent : byte
{
    Ready = 1,
    Texture = 2,
    Title = 3,
    Url = 4,
    Loading = 5,
    Cursor = 6,
    Console = 7,
    Crashed = 8,
    Closed = 9,
    Error = 10,
    Sync = 13,
    AppMessage = 14,
    Restart = 15,
}

// The page cursor, as CEF names it. The plugin maps it onto the game cursor.
internal enum BrowserCursor : byte
{
    Arrow = 0,
    Text = 1,
    Hand = 2,
    ResizeNS = 3,
    ResizeEW = 4,
    ResizeNESW = 5,
    ResizeNWSE = 6,
    Move = 7,
    NotAllowed = 8,
    Wait = 9,
    Crosshair = 10,
}

[Flags]
internal enum BrowserModifiers : byte
{
    None = 0,
    Shift = 1,
    Control = 2,
    Alt = 4,
    LeftButton = 8,
    MiddleButton = 16,
    RightButton = 32,
}

internal enum BrowserMouseButton : byte
{
    Left = 0,
    Middle = 1,
    Right = 2,
}

internal static class BrowserWire
{
    public const int ProtocolVersion = 3;
    public const int MaxPayload = 4 * 1024 * 1024;

    // Little-endian, .NET string prefix. Both ends are .NET.
    public static byte[] Frame(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream(64);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(0);
        write(writer);
        writer.Flush();
        var length = (int)stream.Length - 4;
        stream.Position = 0;
        writer.Write(length);
        writer.Flush();
        return stream.ToArray();
    }

    // Null at end of stream. Throws on a corrupt length.
    public static byte[]? ReadFrame(Stream stream)
    {
        Span<byte> header = stackalloc byte[4];
        if (!Fill(stream, header))
            return null;

        var length = BitConverter.ToInt32(header);
        if (length < 1 || length > MaxPayload)
            throw new InvalidDataException($"Browser pipe frame of {length} bytes.");

        var payload = new byte[length];
        return Fill(stream, payload) ? payload : null;
    }

    private static bool Fill(Stream stream, Span<byte> into)
    {
        var read = 0;
        while (read < into.Length)
        {
            var n = stream.Read(into[read..]);
            if (n <= 0)
                return false;
            read += n;
        }

        return true;
    }
}
