using NoireLib.Draw3D.Scene;
using System.Numerics;

namespace NoireLib.Browser;

/// <summary>How a browser surface is created.</summary>
public sealed record BrowserOptions
{
    /// <summary>The first page. A bare word searches, a host name opens the site.</summary>
    public string Url { get; init; } = "about:blank";

    /// <summary>Page width in pixels (default 1920).</summary>
    public int PixelWidth { get; init; } = 1920;

    /// <summary>Page height in pixels (default 1080).</summary>
    public int PixelHeight { get; init; } = 1080;

    /// <summary>Width of the screen in the world, in metres (default 3). The height follows the pixel aspect.</summary>
    public float Width { get; init; } = 3f;

    /// <summary>Where the screen's centre stands.</summary>
    public Vector3 Position { get; init; }

    /// <summary>How the screen is turned. Its page faces the node's +Z axis.</summary>
    public Quaternion Rotation { get; init; } = Quaternion.Identity;

    /// <summary>The scene the screen lives in, or null for the main scene.</summary>
    public Scene3D? Scene { get; init; }

    /// <summary>Whether the page starts muted.</summary>
    public bool Muted { get; init; }

    /// <summary>Page zoom, 1 for none.</summary>
    public float Zoom { get; init; } = 1f;

    /// <summary>Whether the page keeps no cookies, cache or storage past its life, instead of the persistent profile.</summary>
    public bool Incognito { get; init; }

    /// <summary>Optional name for the node.</summary>
    public string? Name { get; init; }
}
