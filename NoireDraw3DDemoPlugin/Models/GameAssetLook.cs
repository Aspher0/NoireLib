using NoireDraw3DDemoPlugin.Services;
using System.Numerics;

namespace NoireDraw3DDemoPlugin.Models;

// How a spawned game asset draws. Each model holds its own; the service holds the one the next spawn starts from.
internal sealed record GameAssetLook
{
    public GameAssetService.Shading Shade { get; init; } = GameAssetService.Shading.Game;

    public bool UseGameMaterials { get; init; } = true;

    public bool OverrideDye { get; init; }

    public Vector3 Dye { get; init; } = new(0.82f, 0.68f, 0.45f);

    public bool IgnoreSceneLight { get; init; }

    public float DyeReference { get; init; }

    public float NormalStrength { get; init; } = 1f;

    public float SpecularStrength { get; init; }

    public Vector4 Tint { get; init; } = Vector4.One;
}
