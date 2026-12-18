namespace NoireLib.Draw3D.Text;

/// <summary>Which way a text faces.</summary>
public enum TextFacing
{
    /// <summary>Turned to the camera, as a nameplate is (the default).</summary>
    Camera = 0,

    /// <summary>Turned to the camera about the vertical axis only: it stays upright.</summary>
    CameraUpright = 1,

    /// <summary>Laid in the node's own XY plane, turned by the node's rotation.</summary>
    World = 2,
}
