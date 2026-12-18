using System.Numerics;

namespace NoireLib.Draw3D.Text;

/// <summary>How a fly text moves and how long it lives.</summary>
public sealed record FlyTextOptions
{
    /// <summary>How the text looks.</summary>
    public WorldTextStyle Style { get; init; } = new() { Size = 0.5f };

    /// <summary>Lifetime in seconds (default 1.4).</summary>
    public float Duration { get; init; } = 1.4f;

    /// <summary>Speed it leaves with, in world units per second (default 1.2 upward).</summary>
    public Vector3 Velocity { get; init; } = new(0f, 1.2f, 0f);

    /// <summary>Acceleration, in world units per second squared. A downward one bends the path into an arc.</summary>
    public Vector3 Gravity { get; init; }

    /// <summary>Seconds it takes to appear (default 0.08).</summary>
    public float FadeIn { get; init; } = 0.08f;

    /// <summary>Seconds it takes to disappear at the end of its life (default 0.5).</summary>
    public float FadeOut { get; init; } = 0.5f;

    /// <summary>Scale it appears at before settling to 1 (default 1.5). 1 for none.</summary>
    public float PopScale { get; init; } = 1.5f;

    /// <summary>Seconds the pop takes to settle (default 0.15).</summary>
    public float PopDuration { get; init; } = 0.15f;
}
