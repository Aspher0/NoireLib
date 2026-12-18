namespace NoireLib.Draw3D.Scene;

public sealed partial class SceneNode
{
    /// <summary>The light the node casts from its position, null for none.</summary>
    public SceneLight? Light { get; set; }

    /// <summary>Gives the node a light. Returns the node.</summary>
    public SceneNode SetLight(SceneLight light)
    {
        Light = light;
        return this;
    }
}
