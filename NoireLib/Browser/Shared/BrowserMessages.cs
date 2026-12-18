using System;
using System.IO;

namespace NoireLib.Browser.Shared;

// Commands, plugin to host. Each writes itself after the type byte and reads itself from after it.

internal readonly record struct HelloCommand(string Token, int ProtocolVersion)
{
    public void Write(BinaryWriter w) { w.Write((byte)BrowserCommand.Hello); w.Write(Token); w.Write(ProtocolVersion); }
    public static HelloCommand Read(BinaryReader r) => new(r.ReadString(), r.ReadInt32());
}

internal readonly record struct CreateCommand(int Id, int Width, int Height, string Url, bool Muted, float Zoom, bool Incognito)
{
    public void Write(BinaryWriter w)
    {
        w.Write((byte)BrowserCommand.Create); w.Write(Id); w.Write(Width); w.Write(Height); w.Write(Url);
        w.Write(Muted); w.Write(Zoom); w.Write(Incognito);
    }

    public static CreateCommand Read(BinaryReader r)
        => new(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadString(), r.ReadBoolean(), r.ReadSingle(), r.ReadBoolean());
}

// Close, Back, Forward, Stop, MouseLeave: the id alone.
internal readonly record struct IdCommand(BrowserCommand Type, int Id)
{
    public void Write(BinaryWriter w) { w.Write((byte)Type); w.Write(Id); }
    public static IdCommand Read(BrowserCommand type, BinaryReader r) => new(type, r.ReadInt32());
}

// Navigate, Script and ApplySync: the id and a string.
internal readonly record struct TextCommand(BrowserCommand Type, int Id, string Text)
{
    public void Write(BinaryWriter w) { w.Write((byte)Type); w.Write(Id); w.Write(Text); }
    public static TextCommand Read(BrowserCommand type, BinaryReader r) => new(type, r.ReadInt32(), r.ReadString());
}

// Reload (ignore cache), Focus, Mute, SyncEnabled: the id and a flag.
internal readonly record struct FlagCommand(BrowserCommand Type, int Id, bool Value)
{
    public void Write(BinaryWriter w) { w.Write((byte)Type); w.Write(Id); w.Write(Value); }
    public static FlagCommand Read(BrowserCommand type, BinaryReader r) => new(type, r.ReadInt32(), r.ReadBoolean());
}

internal readonly record struct ResizeCommand(int Id, int Width, int Height)
{
    public void Write(BinaryWriter w) { w.Write((byte)BrowserCommand.Resize); w.Write(Id); w.Write(Width); w.Write(Height); }
    public static ResizeCommand Read(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32(), r.ReadInt32());
}

internal readonly record struct ZoomCommand(int Id, float Zoom)
{
    public void Write(BinaryWriter w) { w.Write((byte)BrowserCommand.Zoom); w.Write(Id); w.Write(Zoom); }
    public static ZoomCommand Read(BinaryReader r) => new(r.ReadInt32(), r.ReadSingle());
}

internal readonly record struct MouseMoveCommand(int Id, int X, int Y, BrowserModifiers Modifiers)
{
    public void Write(BinaryWriter w) { w.Write((byte)BrowserCommand.MouseMove); w.Write(Id); w.Write(X); w.Write(Y); w.Write((byte)Modifiers); }
    public static MouseMoveCommand Read(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), (BrowserModifiers)r.ReadByte());
}

internal readonly record struct MouseButtonCommand(int Id, int X, int Y, BrowserMouseButton Button, bool Down, int ClickCount, BrowserModifiers Modifiers)
{
    public void Write(BinaryWriter w)
    {
        w.Write((byte)BrowserCommand.MouseButton); w.Write(Id); w.Write(X); w.Write(Y);
        w.Write((byte)Button); w.Write(Down); w.Write(ClickCount); w.Write((byte)Modifiers);
    }

    public static MouseButtonCommand Read(BinaryReader r)
        => new(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), (BrowserMouseButton)r.ReadByte(), r.ReadBoolean(), r.ReadInt32(), (BrowserModifiers)r.ReadByte());
}

internal readonly record struct WheelCommand(int Id, int X, int Y, int DeltaX, int DeltaY, BrowserModifiers Modifiers)
{
    public void Write(BinaryWriter w)
    {
        w.Write((byte)BrowserCommand.Wheel); w.Write(Id); w.Write(X); w.Write(Y); w.Write(DeltaX); w.Write(DeltaY); w.Write((byte)Modifiers);
    }

    public static WheelCommand Read(BinaryReader r)
        => new(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), (BrowserModifiers)r.ReadByte());
}

internal readonly record struct KeyCommand(int Id, int VirtualKey, int ScanCode, bool Down, bool System, BrowserModifiers Modifiers)
{
    public void Write(BinaryWriter w)
    {
        w.Write((byte)BrowserCommand.Key); w.Write(Id); w.Write(VirtualKey); w.Write(ScanCode); w.Write(Down); w.Write(System); w.Write((byte)Modifiers);
    }

    public static KeyCommand Read(BinaryReader r)
        => new(r.ReadInt32(), r.ReadInt32(), r.ReadInt32(), r.ReadBoolean(), r.ReadBoolean(), (BrowserModifiers)r.ReadByte());
}

internal readonly record struct CharCommand(int Id, int CodePoint, BrowserModifiers Modifiers)
{
    public void Write(BinaryWriter w) { w.Write((byte)BrowserCommand.Char); w.Write(Id); w.Write(CodePoint); w.Write((byte)Modifiers); }
    public static CharCommand Read(BinaryReader r) => new(r.ReadInt32(), r.ReadInt32(), (BrowserModifiers)r.ReadByte());
}

// A message for the host's app, which alone gives the name and the payload a meaning.
internal readonly record struct AppMessageCommand(int Id, string Name, string Payload)
{
    public void Write(BinaryWriter w) { w.Write((byte)BrowserCommand.AppMessage); w.Write(Id); w.Write(Name); w.Write(Payload); }
    public static AppMessageCommand Read(BinaryReader r) => new(r.ReadInt32(), r.ReadString(), r.ReadString());
}

// Events, host to plugin.

internal readonly record struct ReadyEvent(int ProtocolVersion, string CefVersion)
{
    public void Write(BinaryWriter w) { w.Write((byte)BrowserEvent.Ready); w.Write(ProtocolVersion); w.Write(CefVersion); }
    public static ReadyEvent Read(BinaryReader r) => new(r.ReadInt32(), r.ReadString());
}

// Sent once a surface has its shared texture, and again after every resize. Handle 0 = the surface has none.
internal readonly record struct TextureEvent(int Id, long Handle, int Width, int Height)
{
    public void Write(BinaryWriter w) { w.Write((byte)BrowserEvent.Texture); w.Write(Id); w.Write(Handle); w.Write(Width); w.Write(Height); }
    public static TextureEvent Read(BinaryReader r) => new(r.ReadInt32(), r.ReadInt64(), r.ReadInt32(), r.ReadInt32());
}

// Title, Url, Console, Error, Sync, Restart: the id and a string. Console carries the level in the first character;
// Restart, sent with id 0, says why the host is about to exit to be started again.
internal readonly record struct TextEvent(BrowserEvent Type, int Id, string Text)
{
    public void Write(BinaryWriter w) { w.Write((byte)Type); w.Write(Id); w.Write(Text); }
    public static TextEvent Read(BrowserEvent type, BinaryReader r) => new(type, r.ReadInt32(), r.ReadString());
}

internal readonly record struct LoadingEvent(int Id, bool IsLoading, bool CanGoBack, bool CanGoForward)
{
    public void Write(BinaryWriter w) { w.Write((byte)BrowserEvent.Loading); w.Write(Id); w.Write(IsLoading); w.Write(CanGoBack); w.Write(CanGoForward); }
    public static LoadingEvent Read(BinaryReader r) => new(r.ReadInt32(), r.ReadBoolean(), r.ReadBoolean(), r.ReadBoolean());
}

internal readonly record struct CursorEvent(int Id, BrowserCursor Cursor)
{
    public void Write(BinaryWriter w) { w.Write((byte)BrowserEvent.Cursor); w.Write(Id); w.Write((byte)Cursor); }
    public static CursorEvent Read(BinaryReader r) => new(r.ReadInt32(), (BrowserCursor)r.ReadByte());
}

// Crashed, Closed: the id alone.
internal readonly record struct IdEvent(BrowserEvent Type, int Id)
{
    public void Write(BinaryWriter w) { w.Write((byte)Type); w.Write(Id); }
    public static IdEvent Read(BrowserEvent type, BinaryReader r) => new(type, r.ReadInt32());
}

// A message from the host's app.
internal readonly record struct AppMessageEvent(int Id, string Name, string Payload)
{
    public void Write(BinaryWriter w) { w.Write((byte)BrowserEvent.AppMessage); w.Write(Id); w.Write(Name); w.Write(Payload); }
    public static AppMessageEvent Read(BinaryReader r) => new(r.ReadInt32(), r.ReadString(), r.ReadString());
}
