namespace NoireLib.Draw3D.Enums;

/// <summary>When the finished 3D layer is blitted into the game's frame, relative to the game's UI.</summary>
public enum Draw3DLayering
{
    /// <summary>Blits before the native UI by default and skips the blit if that pass is missed.</summary>
    UnderGameUi = 0,

    /// <summary>Blits at present time over the game's UI unless <c>NativeUi.KeepUiOnTop</c> masks it.</summary>
    OverEverything = 1,
}
