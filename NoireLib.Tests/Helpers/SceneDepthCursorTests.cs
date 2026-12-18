using FluentAssertions;
using NoireLib.Helpers;
using System.Numerics;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// Verifies that a physical pointer maps to one unchanged, unscaled native texel.
/// </summary>
public class SceneDepthCursorTests
{
    private static readonly SceneDepthExtent Native = new(1920, 1009, 1920, 1009, 1920, 1009, 1920, 1009);
    private static readonly SceneDepthPointer Pointer = new((nint)1, 144, -1920, 40, -1813, 104, 107, 64, 1920, 1009);
    private static readonly Vector2 Size = new(1920, 1009);

    [Theory]
    [InlineData(-1920, 40)]
    [InlineData(0, 0)]
    public void TryMatch_AgreeingPhysicalAndViewportTexel_ReturnsClientPixel(int left, int top)
    {
        var origin = new Vector2(left, top);
        SceneDepthCursor.TryMatch(Pointer, Pointer, Native, origin, origin + new Vector2(107.75f, 64.25f),
            Size, Size, Vector2.One, out var x, out var y).Should().BeTrue();
        (x, y).Should().Be((107, 64));
    }

    [Fact]
    public void TryMatch_ChangedPhysicalObservation_RejectsEveryStampComponent()
    {
        SceneDepthPointer[] changed =
        [
            Pointer with { Window = 2 }, Pointer with { Dpi = 96 }, Pointer with { OriginX = -1919 },
            Pointer with { OriginY = 41 }, Pointer with { ScreenX = -1812 }, Pointer with { ScreenY = 105 },
            Pointer with { X = 108 }, Pointer with { Y = 65 }, Pointer with { Width = 1919 }, Pointer with { Height = 1008 },
        ];
        foreach (var other in changed)
            Matches(Pointer, other, Native).Should().BeFalse();
    }

    [Fact]
    public void TryMatch_ChangedNativeExtent_RejectsEverySurfaceMismatch()
    {
        SceneDepthExtent[] changed =
        [
            Native with { ActiveWidth = 1280 }, Native with { ActiveHeight = 720 },
            Native with { AllocatedWidth = 2048 }, Native with { AllocatedHeight = 1024 },
            Native with { BackWidth = 1280 }, Native with { BackHeight = 720 },
            Native with { ClientWidth = 1280 }, Native with { ClientHeight = 720 },
        ];
        foreach (var extent in changed)
            Matches(Pointer, Pointer, extent).Should().BeFalse();
    }

    [Theory]
    [InlineData(-1, 0, false)]
    [InlineData(0, -1, false)]
    [InlineData(0, 0, true)]
    [InlineData(1919, 1008, true)]
    [InlineData(1920, 1008, false)]
    [InlineData(1919, 1009, false)]
    public void TryMatch_PointerNearClientBoundary_UsesHalfOpenTexelBounds(int x, int y, bool expected)
    {
        var edge = Pointer with { X = x, Y = y, ScreenX = Pointer.OriginX + x, ScreenY = Pointer.OriginY + y };
        Matches(edge, edge, Native).Should().Be(expected);
    }

    [Theory]
    [InlineData(106.99f, 64, 1920, 1009, 1920, 1009, 1, 1)]
    [InlineData(107, 65, 1920, 1009, 1920, 1009, 1, 1)]
    [InlineData(107, 64, 1921, 1009, 1920, 1009, 1, 1)]
    [InlineData(107, 64, 1920, 1008, 1920, 1009, 1, 1)]
    [InlineData(107, 64, 1920, 1009, 1919, 1009, 1, 1)]
    [InlineData(107, 64, 1920, 1009, 1920, 1008, 1, 1)]
    [InlineData(107, 64, 1920, 1009, 1920, 1009, 1.25f, 1)]
    [InlineData(107, 64, 1920, 1009, 1920, 1009, 1, 0.8f)]
    [InlineData(float.NaN, 64, 1920, 1009, 1920, 1009, 1, 1)]
    [InlineData(107, float.PositiveInfinity, 1920, 1009, 1920, 1009, 1, 1)]
    public void TryMatch_DisagreeingViewportOrDevice_RejectsWithoutClamping(float mx, float my,
        int vw, int vh, int dw, int dh, float sx, float sy)
    {
        SceneDepthCursor.TryMatch(Pointer, Pointer, Native, Vector2.Zero, new(mx, my), new(vw, vh),
            new(dw, dh), new(sx, sy), out var x, out var y).Should().BeFalse();
        (x, y).Should().Be((-1, -1));
    }

    [Fact]
    public void TryMatch_InconsistentPhysicalCoordinatesOrWindow_Rejects()
    {
        SceneDepthPointer[] invalid =
        [
            Pointer with { ScreenX = int.MaxValue, OriginX = int.MinValue },
            Pointer with { ScreenY = 103 }, Pointer with { Window = 0 }, Pointer with { Dpi = 0 },
        ];
        foreach (var point in invalid)
            Matches(point, point, Native).Should().BeFalse();
    }

    private static bool Matches(SceneDepthPointer initial, SceneDepthPointer current, SceneDepthExtent extent)
        => SceneDepthCursor.TryMatch(initial, current, extent, Vector2.Zero, new(initial.X, initial.Y),
            Size, Size, Vector2.One, out _, out _);
}
