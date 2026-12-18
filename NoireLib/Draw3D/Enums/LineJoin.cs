namespace NoireLib.Draw3D.Enums;

/// <summary>How a line or path fills the corner between two segments.</summary>
public enum LineJoin
{
    /// <summary>Extends both edges to a point, falling back to <see cref="Bevel"/> past the miter limit. The default.</summary>
    Miter = 0,

    /// <summary>Cuts the corner flat.</summary>
    Bevel = 1,

    /// <summary>Rounds the corner with an arc of the line's half width.</summary>
    Round = 2,
}
