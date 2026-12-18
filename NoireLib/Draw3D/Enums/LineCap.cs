namespace NoireLib.Draw3D.Enums;

/// <summary>How an open line or path ends.</summary>
public enum LineCap
{
    /// <summary>Cut square at the end point. The default.</summary>
    Butt = 0,

    /// <summary>Cut square half a width past the end point.</summary>
    Square = 1,

    /// <summary>A half disc centered on the end point.</summary>
    Round = 2,
}
