using NoireLib.Draw3D.Assets;
using System;
using System.Numerics;

namespace NoireDraw3DDemoPlugin.Browser;

// The title bar's bitmaps, drawn from signed distances so they stay crisp at any size: the bar itself and the
// icons of its buttons, white on transparent so the material's colour tints them. Built once per process.
internal static class BrowserTitleBarArt
{
    public const int BarWidth = 1024;
    public const int BarHeight = 48;
    public const int IconSize = 64;

    private static GpuTexture? bar;
    private static GpuTexture? globe;
    private static GpuTexture? front;
    private static GpuTexture? close;

    public static GpuTexture Bar => bar ??= TextureLoader.FromRgba(DrawBar(), BarWidth, BarHeight);

    public static GpuTexture Globe => globe ??= TextureLoader.FromRgba(DrawIcon(GlobeDistance, ring: false), IconSize, IconSize);

    public static GpuTexture Front => front ??= TextureLoader.FromRgba(DrawIcon(FrontDistance, ring: true), IconSize, IconSize);

    public static GpuTexture Close => close ??= TextureLoader.FromRgba(DrawIcon(CloseDistance, ring: true), IconSize, IconSize);

    public static void Release()
    {
        bar?.Dispose();
        globe?.Dispose();
        front?.Dispose();
        close?.Dispose();
        bar = globe = front = close = null;
    }

    // A rounded top edge, a vertical gradient, a hairline highlight along the top and a seam along the bottom.
    internal static byte[] DrawBar()
    {
        var pixels = new byte[BarWidth * BarHeight * 4];
        const float radius = 12f;
        var top = new Vector3(0.165f, 0.169f, 0.184f);
        var bottom = new Vector3(0.118f, 0.122f, 0.133f);
        for (var y = 0; y < BarHeight; y++)
        {
            var t = (y + 0.5f) / BarHeight;
            var color = Vector3.Lerp(top, bottom, t);
            if (y == 0)
                color += new Vector3(0.05f);
            if (y == BarHeight - 1)
                color = new Vector3(0.227f, 0.231f, 0.251f);
            for (var x = 0; x < BarWidth; x++)
            {
                // Only the top corners are rounded: the bottom edge meets the page.
                var d = RoundedBoxTop(x + 0.5f, y + 0.5f, BarWidth, BarHeight, radius);
                var a = Coverage(d);
                Put(pixels, x, y, BarWidth, color, a);
            }
        }

        return pixels;
    }

    // An icon centred in its square, optionally on a faint disc that reads as a button.
    internal static byte[] DrawIcon(Func<float, float, float> distance, bool ring)
    {
        var pixels = new byte[IconSize * IconSize * 4];
        const int samples = 3;
        for (var y = 0; y < IconSize; y++)
        {
            for (var x = 0; x < IconSize; x++)
            {
                var glyph = 0f;
                var disc = 0f;
                for (var sy = 0; sy < samples; sy++)
                {
                    for (var sx = 0; sx < samples; sx++)
                    {
                        var px = x + ((sx + 0.5f) / samples) - (IconSize * 0.5f);
                        var py = y + ((sy + 0.5f) / samples) - (IconSize * 0.5f);
                        glyph += Coverage(distance(px, py));
                        disc += Coverage(Circle(px, py, IconSize * 0.47f));
                    }
                }

                glyph /= samples * samples;
                disc /= samples * samples;
                var a = ring ? glyph + ((1f - glyph) * disc * 0.16f) : glyph;
                Put(pixels, x, y, IconSize, Vector3.One, a);
            }
        }

        return pixels;
    }

    // A globe: its outline, the equator and one meridian.
    internal static float GlobeDistance(float x, float y)
    {
        const float r = 20f;
        const float stroke = 2.6f;
        var d = MathF.Abs(Circle(x, y, r)) - stroke * 0.5f;
        d = MathF.Min(d, MathF.Abs(y) - stroke * 0.5f + Outside(x, y, r));
        d = MathF.Min(d, MathF.Abs(Ellipse(x, y, r * 0.45f, r)) - stroke * 0.5f + Outside(x, y, r));
        return d;
    }

    // Two overlapping rounded squares, the front one whole.
    internal static float FrontDistance(float x, float y)
    {
        const float stroke = 2.6f;
        const float half = 11f;
        var back = MathF.Abs(RoundedBox(x + 6f, y - 6f, half, half, 3f)) - stroke * 0.5f;
        var frontFill = RoundedBox(x - 6f, y + 6f, half, half, 3f);
        var frontEdge = MathF.Abs(frontFill) - stroke * 0.5f;
        // The back square stops where the front one covers it.
        back = MathF.Max(back, -(frontFill - stroke * 0.5f - 1.5f));
        return MathF.Min(back, frontEdge);
    }

    internal static float CloseDistance(float x, float y)
    {
        const float stroke = 2.8f;
        const float arm = 10f;
        var a = Segment(x, y, -arm, -arm, arm, arm) - stroke * 0.5f;
        var b = Segment(x, y, -arm, arm, arm, -arm) - stroke * 0.5f;
        return MathF.Min(a, b);
    }

    private static float Outside(float x, float y, float r) => MathF.Max(0f, Circle(x, y, r)) * 4f;

    private static float Circle(float x, float y, float r) => MathF.Sqrt((x * x) + (y * y)) - r;

    private static float Ellipse(float x, float y, float a, float b)
    {
        // Distance scaled by the smaller radius: exact enough for a stroke.
        var k = MathF.Sqrt((x * x) / (a * a) + (y * y) / (b * b));
        return (k - 1f) * MathF.Min(a, b);
    }

    private static float Segment(float x, float y, float ax, float ay, float bx, float by)
    {
        var px = x - ax;
        var py = y - ay;
        var dx = bx - ax;
        var dy = by - ay;
        var h = Math.Clamp(((px * dx) + (py * dy)) / ((dx * dx) + (dy * dy)), 0f, 1f);
        var ex = px - (dx * h);
        var ey = py - (dy * h);
        return MathF.Sqrt((ex * ex) + (ey * ey));
    }

    private static float RoundedBox(float x, float y, float halfW, float halfH, float r)
    {
        var qx = MathF.Abs(x) - halfW + r;
        var qy = MathF.Abs(y) - halfH + r;
        var outside = MathF.Sqrt((MathF.Max(qx, 0f) * MathF.Max(qx, 0f)) + (MathF.Max(qy, 0f) * MathF.Max(qy, 0f)));
        return outside + MathF.Min(MathF.Max(qx, qy), 0f) - r;
    }

    // A box filling the bitmap whose top corners are rounded.
    private static float RoundedBoxTop(float x, float y, float w, float h, float r)
    {
        var cx = x - (w * 0.5f);
        var cy = y - (h * 0.5f);
        var box = RoundedBox(cx, cy, w * 0.5f, h * 0.5f, r);
        var lower = MathF.Max(MathF.Abs(cx) - (w * 0.5f), MathF.Max(cy - (h * 0.5f), -(cy - r + (h * 0.5f))));
        return MathF.Min(box, lower);
    }

    private static float Coverage(float d) => Math.Clamp(0.5f - d, 0f, 1f);

    private static void Put(byte[] pixels, int x, int y, int width, Vector3 color, float alpha)
    {
        var i = ((y * width) + x) * 4;
        pixels[i] = (byte)Math.Clamp(color.X * 255f + 0.5f, 0f, 255f);
        pixels[i + 1] = (byte)Math.Clamp(color.Y * 255f + 0.5f, 0f, 255f);
        pixels[i + 2] = (byte)Math.Clamp(color.Z * 255f + 0.5f, 0f, 255f);
        pixels[i + 3] = (byte)Math.Clamp(alpha * 255f + 0.5f, 0f, 255f);
    }
}
