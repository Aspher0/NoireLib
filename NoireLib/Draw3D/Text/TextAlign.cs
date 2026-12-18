namespace NoireLib.Draw3D.Text;

/// <summary>Where a text's lines sit relative to its position.</summary>
public enum TextAlign
{
    /// <summary>Each line is centred on the position (the default).</summary>
    Center = 0,

    /// <summary>Each line starts at the position.</summary>
    Left = 1,

    /// <summary>Each line ends at the position.</summary>
    Right = 2,
}
