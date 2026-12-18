using System;

namespace NoireLib.BrowserHost;

/// <summary>What the plugin asked for when it created a surface.</summary>
public sealed class SurfaceSetup
{
    internal SurfaceSetup(int id, int width, int height, string url, bool muted, float zoom, bool incognito, HostEnvironment environment, Action<byte[]> sink)
    {
        Id = id;
        Width = width;
        Height = height;
        Url = url;
        Muted = muted;
        Zoom = zoom <= 0f ? 1f : zoom;
        Incognito = incognito;
        Environment = environment;
        Sink = sink;
    }

    /// <summary>The surface's id, shared with the plugin.</summary>
    public int Id { get; }

    /// <summary>Texture width in pixels.</summary>
    public int Width { get; }

    /// <summary>Texture height in pixels.</summary>
    public int Height { get; }

    /// <summary>The first page, as the plugin wrote it.</summary>
    public string Url { get; }

    /// <summary>Whether the pages start muted.</summary>
    public bool Muted { get; }

    /// <summary>Page zoom, 1 for none.</summary>
    public float Zoom { get; }

    /// <summary>Whether the pages keep nothing past their life (the global in-memory context) instead of the profile.</summary>
    public bool Incognito { get; }

    /// <summary>The host's shared state.</summary>
    public HostEnvironment Environment { get; }

    // Frames to the plugin.
    internal Action<byte[]> Sink { get; }
}
