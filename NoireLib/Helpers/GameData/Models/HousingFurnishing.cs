namespace NoireLib.Helpers;

/// <summary>A housing item the game can place, and the scene file it spawns.</summary>
/// <param name="ItemId">The Item sheet row of the furnishing.</param>
/// <param name="Name">The item's name in the client's language.</param>
/// <param name="ModelKey">The number the scene path is built from.</param>
/// <param name="ScenePath">The archive path of the item's <c>.sgb</c>.</param>
/// <param name="Outdoor">True for a yard item, false for an interior furnishing.</param>
public sealed record HousingFurnishing(uint ItemId, string Name, ushort ModelKey, string ScenePath, bool Outdoor);
