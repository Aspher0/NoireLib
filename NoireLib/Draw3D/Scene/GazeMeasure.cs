namespace NoireLib.Draw3D.Scene;

/// <summary>What an object's visible fraction is measured against.</summary>
public enum GazeMeasure
{
    /// <summary>Against the whole object: what is off screen counts as not visible. The game world and other Draw3D objects hide it (the default).</summary>
    WholeObject = 0,

    /// <summary>Against the whole object. Only the game world and its characters hide it.</summary>
    WholeObjectWorldOnly = 1,

    /// <summary>Against the part of the object that is on screen. The game world and other Draw3D objects hide it.</summary>
    OnScreenPart = 2,
}
