using NoireLib.Draw3D.Assets;
using NoireLib.Draw3D.Text;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

public sealed partial class SceneNode
{
    private string? text;
    private WorldTextStyle textStyle = new();

    // Draw thread. What the text was last built from, and what it holds.
    internal volatile bool TextDirty;
    internal nint TextIdentity;
    internal float TextStepPx;

    // Render thread writes, draw thread reads: how tall a line stood on screen when last placed.
    internal float TextScreenPx;
    internal readonly List<GpuTexture> TextTextures = new();
    internal readonly List<SceneNode> TextPages = new();

    // Render thread. The text's size and the rotation turning it to the camera, applied on top of the node's own.
    internal bool FacingActive;
    internal Quaternion FacingRotation = Quaternion.Identity;
    internal float FacingScale = 1f;

    // A fly text's course.
    internal FlyTextOptions? Fly;
    internal float FlyStart = -1f;
    internal Vector3 FlyOrigin;

    /// <summary>The text the node draws, null for none. Assigning rebuilds it on the next frame.</summary>
    public string? Text
    {
        get => text;
        set
        {
            if (string.Equals(text, value, StringComparison.Ordinal))
                return;

            text = value;
            MarkTextDirty();
        }
    }

    /// <summary>How the node's text looks. Assigning applies on the next frame.</summary>
    public WorldTextStyle TextStyle
    {
        get => textStyle;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (ReferenceEquals(textStyle, value))
                return;

            textStyle = value;
            MarkTextDirty();
        }
    }

    /// <summary>Makes the node draw a text, replacing its mesh. Fluent.</summary>
    /// <param name="value">The text. Lines break on a line feed.</param>
    /// <param name="style">How it looks, or null to keep the current style.</param>
    /// <returns>This node.</returns>
    public SceneNode SetText(string value, WorldTextStyle? style = null)
    {
        if (style != null)
            textStyle = style;
        text = value;
        MarkTextDirty();
        return this;
    }

    private void MarkTextDirty()
    {
        TextDirty = true;
        WorldTextService.Register(this);
    }

    internal bool HasText => text != null;

    // Caller holds GraphLock.
    private void ReleaseText()
    {
        text = null;
        Fly = null;
        foreach (var texture in TextTextures)
            texture.Dispose();
        TextTextures.Clear();
        TextPages.Clear();
    }
}
