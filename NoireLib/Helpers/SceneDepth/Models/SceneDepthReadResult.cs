namespace NoireLib.Helpers;

/// <summary>Represents a raw depth observation or its failure reason.</summary>
public readonly struct SceneDepthReadResult
{
    internal SceneDepthReadResult(SceneDepthReadStatus status, SceneDepthObservation? observation = null)
    {
        Status = status;
        Observation = observation;
    }

    /// <summary>Gets the terminal request status.</summary>
    public SceneDepthReadStatus Status { get; }

    /// <summary>Gets the historical native sample, or null when no sample was obtained.</summary>
    public SceneDepthObservation? Observation { get; }
}
