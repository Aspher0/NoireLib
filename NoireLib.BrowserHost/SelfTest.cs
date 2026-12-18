using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using CefSharp;

namespace NoireLib.BrowserHost;

// One surface of the host's app rendered without a plugin, written to a PNG: a check on a build machine.
internal static class SelfTest
{
    public static int Run(Dictionary<string, string?> options, string dataDirectory, BrowserHostApp app)
    {
        var url = options.GetValueOrDefault("selftest") ?? "https://example.com";
        var output = options.GetValueOrDefault("arg0") ?? Path.Combine(dataDirectory, "selftest.png");
        int.TryParse(options.GetValueOrDefault("arg1"), out var width);
        int.TryParse(options.GetValueOrDefault("arg2"), out var height);
        if (width <= 0)
            width = 1280;
        if (height <= 0)
            height = 720;
        if (!int.TryParse(options.GetValueOrDefault("wait"), out var waitSeconds))
            waitSeconds = 9;

        var device = SharedDevice.Create(0);
        if (device == null)
        {
            HostLog.Error("no D3D11 device");
            return 3;
        }

        var environment = new HostEnvironment(dataDirectory, options.GetValueOrDefault("lang") ?? "fr-FR", device);
        try
        {
            if (!BrowserHostRuntime.Initialize(environment, app))
                return 4;

            app.PrepareSelfTest(environment);
            var events = 0;
            var setup = new SurfaceSetup(1, width, height, url, muted: true, zoom: 1f, incognito: !options.ContainsKey("profile"), environment, _ => Interlocked.Increment(ref events));
            using var surface = app.CreateSurface(setup);
            surface.Announce();

            // The first launch after a build starts its subprocesses slowly (fresh binaries get scanned).
            var firstPaint = 0;
            while (surface.Paints == 0 && firstPaint < 60)
            {
                Thread.Sleep(500);
                firstPaint++;
            }

            HostLog.Info($"first paint after {firstPaint * 0.5:0.0} s");
            Thread.Sleep(TimeSpan.FromSeconds(waitSeconds));
            surface.MouseMove(width / 2, height / 2, CefEventFlags.None);
            Thread.Sleep(500);
            if (TryPoint(options.GetValueOrDefault("click"), out var x, out var y))
            {
                surface.MouseButton(x, y, MouseButtonType.Left, true, 1, CefEventFlags.None);
                surface.MouseButton(x, y, MouseButtonType.Left, false, 1, CefEventFlags.None);
                Thread.Sleep(TimeSpan.FromSeconds(double.TryParse(options.GetValueOrDefault("settle"), System.Globalization.CultureInfo.InvariantCulture, out var settle) ? settle : 1.5));
            }

            // A script's answer from the active page, to check what a page ran.
            var evaluation = string.Empty;
            if (options.GetValueOrDefault("eval") is { Length: > 0 } script && surface.ActivePage is { Initialized: true } active)
            {
                var response = active.Browser.EvaluateScriptAsync(script, TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
                evaluation = response.Success ? $" eval={response.Result}" : $" eval-error={response.Message}";
            }

            var pixels = surface.ReadBack();
            if (pixels == null)
            {
                HostLog.Error("no pixels");
                return 6;
            }

            WritePng(output, pixels, surface.Renderer.Width, surface.Renderer.Height);
            var page = surface.ActivePage;
            Console.WriteLine($"OK surface {surface.Renderer.Width}x{surface.Renderer.Height} paints={surface.Paints} events={events}{evaluation} title='{page?.Title}' url={page?.Url} wrote {output}");
            return 0;
        }
        finally
        {
            environment.DisposeProfile();
            Cef.Shutdown();
            app.Dispose();
            device.Dispose();
        }
    }

    private static bool TryPoint(string? text, out int x, out int y)
    {
        x = y = 0;
        var parts = text?.Split(',');
        return parts is { Length: 2 } && int.TryParse(parts[0], out x) && int.TryParse(parts[1], out y);
    }

    // BGRA to a 32-bit PNG without a library: an uncompressed deflate stream is enough for a check image.
    private static void WritePng(string path, byte[] bgra, int width, int height)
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

        var raw = new byte[height * (width * 4 + 1)];
        var o = 0;
        for (var y = 0; y < height; y++)
        {
            raw[o++] = 0;
            var row = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var i = row + x * 4;
                raw[o++] = bgra[i + 2];
                raw[o++] = bgra[i + 1];
                raw[o++] = bgra[i];
                raw[o++] = 255;
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new System.IO.Compression.ZLibStream(compressed, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);
        Chunk(writer, "IDAT", compressed.ToArray());
        Chunk(writer, "IEND", Array.Empty<byte>());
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

    private static void WriteBig(byte[] into, int at, int value)
    {
        into[at] = (byte)(value >> 24);
        into[at + 1] = (byte)(value >> 16);
        into[at + 2] = (byte)(value >> 8);
        into[at + 3] = (byte)value;
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var buffer in new[] { a, b })
        {
            foreach (var value in buffer)
            {
                crc ^= value;
                for (var k = 0; k < 8; k++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        return ~crc;
    }
}
