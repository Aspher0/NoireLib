namespace NoireLib.Draw3D.Scene;

/// <summary>What of a character has to be inside a trigger volume for it to count as inside.</summary>
public enum TriggerBody
{
    /// <summary>The line from the feet to the top of the character's collision sphere, with no width.</summary>
    Dot = 0,

    /// <summary>The same line with the width of the collision sphere (the default).</summary>
    Capsule = 1,
}
