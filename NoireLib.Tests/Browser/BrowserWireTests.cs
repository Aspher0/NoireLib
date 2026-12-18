using FluentAssertions;
using NoireLib.Browser.Shared;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;

namespace NoireLib.Tests;

/// <summary>Every message crosses the pipe as one length-prefixed frame and reads back as written.</summary>
public class BrowserWireTests
{
    private static BinaryReader Payload(byte[] frame)
    {
        var stream = new MemoryStream(frame);
        var payload = BrowserWire.ReadFrame(stream)!;
        stream.Position.Should().Be(frame.Length, "one frame is consumed whole");
        return new BinaryReader(new MemoryStream(payload), Encoding.UTF8);
    }

    [Fact]
    public void AFrame_CarriesItsLength_AndReadsBackWhole()
    {
        var frame = BrowserWire.Frame(w => new HelloCommand("token", 1).Write(w));

        using var r = Payload(frame);
        ((BrowserCommand)r.ReadByte()).Should().Be(BrowserCommand.Hello);
        HelloCommand.Read(r).Should().Be(new HelloCommand("token", 1));
    }

    [Fact]
    public void TwoFrames_ReadOneAtATime()
    {
        var a = BrowserWire.Frame(w => new IdCommand(BrowserCommand.Back, 7).Write(w));
        var b = BrowserWire.Frame(w => new ZoomCommand(7, 1.5f).Write(w));
        var stream = new MemoryStream(a.Concat(b).ToArray());

        BrowserWire.ReadFrame(stream)!.Length.Should().Be(a.Length - 4);
        BrowserWire.ReadFrame(stream)!.Length.Should().Be(b.Length - 4);
        BrowserWire.ReadFrame(stream).Should().BeNull("the stream ended");
    }

    [Fact]
    public void ACorruptLength_Throws()
    {
        var stream = new MemoryStream(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F, 1 });
        var act = () => BrowserWire.ReadFrame(stream);
        act.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Commands_RoundTrip()
    {
        var create = new CreateCommand(3, 1920, 1080, "https://example.com", true, 1.25f, true);
        using (var r = Payload(BrowserWire.Frame(w => create.Write(w))))
        {
            r.ReadByte();
            CreateCommand.Read(r).Should().Be(create);
        }

        var mouse = new MouseButtonCommand(3, 10, 20, BrowserMouseButton.Right, true, 2, BrowserModifiers.Control | BrowserModifiers.LeftButton);
        using (var r = Payload(BrowserWire.Frame(w => mouse.Write(w))))
        {
            r.ReadByte();
            MouseButtonCommand.Read(r).Should().Be(mouse);
        }

        var key = new KeyCommand(3, 0x41, 30, true, false, BrowserModifiers.Shift);
        using (var r = Payload(BrowserWire.Frame(w => key.Write(w))))
        {
            r.ReadByte();
            KeyCommand.Read(r).Should().Be(key);
        }

        var text = new TextCommand(BrowserCommand.Navigate, 3, "héllo wörld");
        using (var r = Payload(BrowserWire.Frame(w => text.Write(w))))
        {
            TextCommand.Read((BrowserCommand)r.ReadByte(), r).Should().Be(text);
        }

        var wheel = new WheelCommand(3, 1, 2, -120, 240, BrowserModifiers.None);
        using (var r = Payload(BrowserWire.Frame(w => wheel.Write(w))))
        {
            r.ReadByte();
            WheelCommand.Read(r).Should().Be(wheel);
        }

        var app = new AppMessageCommand(3, "newtab", "https://example.com");
        using (var r = Payload(BrowserWire.Frame(w => app.Write(w))))
        {
            ((BrowserCommand)r.ReadByte()).Should().Be(BrowserCommand.AppMessage);
            AppMessageCommand.Read(r).Should().Be(app);
        }
    }

    [Fact]
    public void Events_RoundTrip()
    {
        var texture = new TextureEvent(3, 0x7FFF_FFFF_1234L, 1920, 1080);
        using (var r = Payload(BrowserWire.Frame(w => texture.Write(w))))
        {
            ((BrowserEvent)r.ReadByte()).Should().Be(BrowserEvent.Texture);
            TextureEvent.Read(r).Should().Be(texture);
        }

        var loading = new LoadingEvent(3, false, true, false);
        using (var r = Payload(BrowserWire.Frame(w => loading.Write(w))))
        {
            r.ReadByte();
            LoadingEvent.Read(r).Should().Be(loading);
        }

        var cursor = new CursorEvent(3, BrowserCursor.Hand);
        using (var r = Payload(BrowserWire.Frame(w => cursor.Write(w))))
        {
            r.ReadByte();
            CursorEvent.Read(r).Should().Be(cursor);
        }

        var ready = new ReadyEvent(BrowserWire.ProtocolVersion, "152.0.0");
        using (var r = Payload(BrowserWire.Frame(w => ready.Write(w))))
        {
            r.ReadByte();
            ReadyEvent.Read(r).Should().Be(ready);
        }

        var app = new AppMessageEvent(3, "stats", "{\"tabs\":2}");
        using (var r = Payload(BrowserWire.Frame(w => app.Write(w))))
        {
            ((BrowserEvent)r.ReadByte()).Should().Be(BrowserEvent.AppMessage);
            AppMessageEvent.Read(r).Should().Be(app);
        }
    }
}
