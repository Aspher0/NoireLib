namespace NoireLib.Draw3D.Text;

/// <summary>Where a text's glyphs come from.</summary>
public enum TextFont
{
    /// <summary>The interface font, from Dalamud's own atlas, at the size the interface uses (the default). Soft once a glyph covers many pixels.</summary>
    Dalamud = 0,

    /// <summary>Dalamud's own face built at several sizes, the one a text takes being at least its height on screen. Built in the background and cached on disk.</summary>
    Sharp = 1,
}
