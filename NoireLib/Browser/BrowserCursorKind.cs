namespace NoireLib.Browser;

/// <summary>The cursor a page asks for.</summary>
public enum BrowserCursorKind
{
    /// <summary>The arrow.</summary>
    Arrow = 0,

    /// <summary>Over text.</summary>
    Text = 1,

    /// <summary>Over a link.</summary>
    Hand = 2,

    /// <summary>A vertical resize.</summary>
    ResizeNS = 3,

    /// <summary>A horizontal resize.</summary>
    ResizeEW = 4,

    /// <summary>A diagonal resize.</summary>
    ResizeNESW = 5,

    /// <summary>The other diagonal resize.</summary>
    ResizeNWSE = 6,

    /// <summary>Something draggable.</summary>
    Move = 7,

    /// <summary>Nothing can be dropped here.</summary>
    NotAllowed = 8,

    /// <summary>The page is busy.</summary>
    Wait = 9,

    /// <summary>A crosshair.</summary>
    Crosshair = 10,
}
