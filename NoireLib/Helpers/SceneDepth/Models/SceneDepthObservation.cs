namespace NoireLib.Helpers;

/// <summary>Describes one stored texel of the game's scene depth texture copied during a UI draw.</summary>
public sealed class SceneDepthObservation
{
    internal SceneDepthObservation(int x, int y, bool cursor, uint d24, in SceneDepthExtent extent, ulong draw, long timestamp)
    {
        Texel = (x, y);
        FromPhysicalCursor = cursor;
        RawD24 = d24;
        ActiveSize = (extent.ActiveWidth, extent.ActiveHeight);
        AllocatedSize = (extent.AllocatedWidth, extent.AllocatedHeight);
        BackBufferSize = (extent.BackWidth, extent.BackHeight);
        ClientSize = (extent.ClientWidth, extent.ClientHeight);
        SubmissionUiDraw = draw;
        SubmissionTimestamp = timestamp;
    }

    /// <summary>Gets the zero-based native texture index.</summary>
    public (int X, int Y) Texel { get; }

    /// <summary>Gets whether the index matched a validated physical client pixel.</summary>
    public bool FromPhysicalCursor { get; }

    /// <summary>Gets the unsigned 24-bit stored depth without stencil.</summary>
    public uint RawD24 { get; }

    /// <summary>Gets the normalized stored depth, not a linear distance.</summary>
    public double NormalizedDepth => RawD24 / 16777215d;

    /// <summary>Gets the declared active scene texture dimensions.</summary>
    public (int Width, int Height) ActiveSize { get; }

    /// <summary>Gets the allocated native texture dimensions.</summary>
    public (int Width, int Height) AllocatedSize { get; }

    /// <summary>Gets the source-time swap-chain backbuffer dimensions.</summary>
    public (int Width, int Height) BackBufferSize { get; }

    /// <summary>Gets the source-time game client dimensions.</summary>
    public (int Width, int Height) ClientSize { get; }

    /// <summary>Gets the UI draw counter at copy submission, not a world frame or present index.</summary>
    public ulong SubmissionUiDraw { get; }

    /// <summary>Gets the monotonic <see cref="System.Diagnostics.Stopwatch"/> timestamp around copy submission.</summary>
    public long SubmissionTimestamp { get; }
}
