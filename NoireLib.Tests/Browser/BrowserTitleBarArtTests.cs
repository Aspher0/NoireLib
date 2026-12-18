using FluentAssertions;
using NoireDraw3DDemoPlugin.Browser;
using System;
using System.IO;
using Xunit;

namespace NoireLib.Tests.Browser;

public class BrowserTitleBarArtTests
{
    [Fact]
    public void Bar_has_rounded_top_corners_and_a_solid_body()
    {
        var pixels = BrowserTitleBarArt.DrawBar();
        Alpha(pixels, BrowserTitleBarArt.BarWidth, 0, 0).Should().Be(0, "the top-left corner is cut");
        Alpha(pixels, BrowserTitleBarArt.BarWidth, BrowserTitleBarArt.BarWidth - 1, 0).Should().Be(0, "the top-right corner is cut");
        Alpha(pixels, BrowserTitleBarArt.BarWidth, 0, BrowserTitleBarArt.BarHeight - 1).Should().Be(255, "the bottom corners meet the page");
        Alpha(pixels, BrowserTitleBarArt.BarWidth, BrowserTitleBarArt.BarWidth / 2, BrowserTitleBarArt.BarHeight / 2).Should().Be(255);
        Alpha(pixels, BrowserTitleBarArt.BarWidth, 20, 20).Should().Be(255);
    }

    [Theory]
    [InlineData("globe", false)]
    [InlineData("front", true)]
    [InlineData("close", true)]
    public void Icons_have_ink_in_the_middle_and_none_at_the_corners(string name, bool ring)
    {
        Func<float, float, float> distance = name switch
        {
            "globe" => BrowserTitleBarArt.GlobeDistance,
            "front" => BrowserTitleBarArt.FrontDistance,
            _ => BrowserTitleBarArt.CloseDistance,
        };
        var pixels = BrowserTitleBarArt.DrawIcon(distance, ring);
        var size = BrowserTitleBarArt.IconSize;
        Alpha(pixels, size, 0, 0).Should().Be(0);
        Alpha(pixels, size, size - 1, size - 1).Should().Be(0);

        var ink = 0;
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] > 200)
                ink++;
        }

        ink.Should().BeInRange(60, 1200, "a stroke icon covers a small part of its square");
        if (ring)
            Alpha(pixels, size, size / 2, 3).Should().BeInRange(20, 60, "the disc behind a button is faint");
    }

    // A contact sheet to look at: the bar, then the three icons on a dark background.
    [Fact]
    public void Contact_sheet_is_written()
    {
        var path = Path.Combine(Path.GetTempPath(), "NoireBrowserTitleBarArt.png");
        var w = BrowserTitleBarArt.BarWidth;
        var h = BrowserTitleBarArt.BarHeight + 8 + (BrowserTitleBarArt.IconSize * 2);
        var sheet = new byte[w * h * 4];
        Blit(sheet, w, BrowserTitleBarArt.DrawBar(), BrowserTitleBarArt.BarWidth, BrowserTitleBarArt.BarHeight, 0, 0, new[] { (byte)255, (byte)255, (byte)255 });
        var y = BrowserTitleBarArt.BarHeight + 8;
        var tints = new[] { new[] { (byte)158, (byte)168, (byte)184 }, new[] { (byte)138, (byte)181, (byte)247 }, new[] { (byte)250, (byte)92, (byte)92 } };
        var icons = new[] { BrowserTitleBarArt.DrawIcon(BrowserTitleBarArt.GlobeDistance, false), BrowserTitleBarArt.DrawIcon(BrowserTitleBarArt.FrontDistance, true), BrowserTitleBarArt.DrawIcon(BrowserTitleBarArt.CloseDistance, true) };
        for (var i = 0; i < icons.Length; i++)
        {
            Blit(sheet, w, icons[i], BrowserTitleBarArt.IconSize, BrowserTitleBarArt.IconSize, i * (BrowserTitleBarArt.IconSize + 8), y, tints[i]);
            Blit(sheet, w, Scale(icons[i], BrowserTitleBarArt.IconSize, 2), BrowserTitleBarArt.IconSize * 2, BrowserTitleBarArt.IconSize * 2, 300 + i * (BrowserTitleBarArt.IconSize * 2 + 8), y, tints[i]);
        }

        WritePng(path, sheet, w, h);
        File.Exists(path).Should().BeTrue();
    }

    private static byte Alpha(byte[] pixels, int width, int x, int y) => pixels[(((y * width) + x) * 4) + 3];

    // Nearest-neighbour upscale, to see the pixels.
    private static byte[] Scale(byte[] src, int size, int factor)
    {
        var out_ = new byte[size * factor * size * factor * 4];
        for (var y = 0; y < size * factor; y++)
        {
            for (var x = 0; x < size * factor; x++)
            {
                var s = (((y / factor) * size) + (x / factor)) * 4;
                var d = ((y * size * factor) + x) * 4;
                Array.Copy(src, s, out_, d, 4);
            }
        }

        return out_;
    }

    // Straight-alpha source over a dark grey, tinted.
    private static void Blit(byte[] sheet, int sheetWidth, byte[] src, int w, int h, int atX, int atY, byte[] tint)
    {
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var s = ((y * w) + x) * 4;
                var d = (((atY + y) * sheetWidth) + atX + x) * 4;
                var a = src[s + 3] / 255f;
                for (var c = 0; c < 3; c++)
                    sheet[d + c] = (byte)((src[s + c] * tint[c] / 255f * a) + (40 * (1f - a)));
                sheet[d + 3] = 255;
            }
        }
    }

    private static void WritePng(string path, byte[] rgba, int width, int height)
    {
        using var file = File.Create(path);
        using var writer = new BinaryWriter(file);
        writer.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        WriteBig(ihdr, 0, width);
        WriteBig(ihdr, 4, height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        Chunk(writer, "IHDR", ihdr);

        var raw = new byte[height * ((width * 4) + 1)];
        var o = 0;
        for (var y = 0; y < height; y++)
        {
            raw[o++] = 0;
            Array.Copy(rgba, y * width * 4, raw, o, width * 4);
            o += width * 4;
        }

        using var compressed = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw);
        Chunk(writer, "IDAT", compressed.ToArray());
        Chunk(writer, "IEND", Array.Empty<byte>());
    }

    private static void WriteBig(byte[] into, int at, int value)
    {
        into[at] = (byte)(value >> 24);
        into[at + 1] = (byte)(value >> 16);
        into[at + 2] = (byte)(value >> 8);
        into[at + 3] = (byte)value;
    }

    private static void Chunk(BinaryWriter writer, string type, byte[] data)
    {
        var length = new byte[4];
        WriteBig(length, 0, data.Length);
        writer.Write(length);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        writer.Write(typeBytes);
        writer.Write(data);
        var crc = Crc32(typeBytes, data);
        var crcBytes = new byte[4];
        WriteBig(crcBytes, 0, (int)crc);
        writer.Write(crcBytes);
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var chunk in new[] { a, b })
        {
            foreach (var value in chunk)
            {
                crc ^= value;
                for (var k = 0; k < 8; k++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        return ~crc;
    }
}
