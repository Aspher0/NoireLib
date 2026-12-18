using NoireLib.Draw3D.Materials;
using NoireLib.UI;
using System;
using System.Numerics;

namespace NoireLib.Draw3D.Text;

/// <summary>How a text in the world looks.</summary>
public sealed record WorldTextStyle
{
    /// <summary>Height of one line in world units (default 0.4). Ignored while <see cref="ScreenPixels"/> is set.</summary>
    public float Size { get; init; } = 0.4f;

    /// <summary>Height of one line in screen pixels, whatever the distance. 0 (the default) sizes the text by <see cref="Size"/>.</summary>
    public float ScreenPixels { get; init; }

    /// <summary>Text color in straight alpha.</summary>
    public Vector4 Color { get; init; } = new(1f, 1f, 1f, 1f);

    /// <summary>Outline color in straight alpha. Alpha 0 draws none.</summary>
    public Vector4 OutlineColor { get; init; } = new(0f, 0f, 0f, 0.9f);

    /// <summary>Outline thickness as a share of the line height (default 0.05).</summary>
    public float OutlineWidth { get; init; } = 0.05f;

    /// <summary>Shadow color in straight alpha. Alpha 0 (the default) draws none.</summary>
    public Vector4 ShadowColor { get; init; }

    /// <summary>Shadow offset as a share of the line height, X to the right and Y down.</summary>
    public Vector2 ShadowOffset { get; init; } = new(0.06f, 0.06f);

    /// <summary>Which way the text faces.</summary>
    public TextFacing Facing { get; init; } = TextFacing.Camera;

    /// <summary>Where the lines sit relative to the position.</summary>
    public TextAlign Align { get; init; } = TextAlign.Center;

    /// <summary>Distance between two lines as a multiple of the line height (default 1).</summary>
    public float LineSpacing { get; init; } = 1f;

    /// <summary>Where the glyphs come from.</summary>
    public TextFont Font { get; init; } = TextFont.Dalamud;

    /// <summary>A face of the plugin's own, built at several sizes in the background and cached on disk. Takes over from <see cref="Font"/>.</summary>
    public NoireFont? Face { get; init; }

    /// <summary>Whether the game world hides the text (default true). Off, it shows through everything.</summary>
    public bool Occluded { get; init; } = true;

    /// <summary>Opacity kept where the game world hides the text, from 0 (hidden, the default) to 1.</summary>
    public float OccludedAlpha { get; init; }

    /// <summary>Distance from the camera, in world units, at which the text starts to fade out. No fade unless <see cref="FadeEnd"/> is larger.</summary>
    public float FadeStart { get; init; }

    /// <summary>Distance from the camera, in world units, at which the text is fully faded out and no longer drawn.</summary>
    public float FadeEnd { get; init; }

    /// <summary>The last word on the material the text draws with, given the one built from this style.</summary>
    public Func<Material, Material>? Material { get; init; }
}
