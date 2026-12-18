using FluentAssertions;
using NoireLib.Browser;
using NoireLib.Browser.Internal;
using System;
using System.Numerics;
using Xunit;

namespace NoireLib.Tests;

/// <summary>The cursor ray against a screen: which pixel it lands on, whatever the screen's pose.</summary>
public class BrowserPointerTests
{
    private const float Width = 3f;
    private const int PixelWidth = 1920;
    private const int PixelHeight = 1080;

    [Fact]
    public void TheCentre_IsTheMiddlePixel_AndTheCornersAreTheCorners()
    {
        var world = Matrix4x4.Identity;

        BrowserPointer.TryHitPlane(in world, new Vector3(0f, 0f, 5f), -Vector3.UnitZ, Width, PixelWidth, PixelHeight, true, out var distance, out var pixel).Should().BeTrue();
        distance.Should().BeApproximately(5f, 1e-4f);
        pixel.Should().Be(new Vector2(960f, 540f));

        var height = Width * PixelHeight / PixelWidth;
        BrowserPointer.TryHitPlane(in world, new Vector3(-Width / 2f, height / 2f, 5f), -Vector3.UnitZ, Width, PixelWidth, PixelHeight, true, out _, out var topLeft).Should().BeTrue();
        topLeft.Should().Be(Vector2.Zero);
        BrowserPointer.TryHitPlane(in world, new Vector3(Width / 2f, -height / 2f, 5f), -Vector3.UnitZ, Width, PixelWidth, PixelHeight, true, out _, out var bottomRight).Should().BeTrue();
        bottomRight.Should().Be(new Vector2(PixelWidth, PixelHeight));
    }

    [Fact]
    public void ARayPastTheEdge_MissesUnlessAskedToContinue()
    {
        var world = Matrix4x4.Identity;

        BrowserPointer.TryHitPlane(in world, new Vector3(2f, 0f, 5f), -Vector3.UnitZ, Width, PixelWidth, PixelHeight, true, out _, out _).Should().BeFalse();
        BrowserPointer.TryHitPlane(in world, new Vector3(2f, 0f, 5f), -Vector3.UnitZ, Width, PixelWidth, PixelHeight, false, out _, out var pixel).Should().BeTrue();
        pixel.X.Should().BeGreaterThan(PixelWidth);
    }

    [Fact]
    public void ARayFromBehindOrParallel_Misses()
    {
        var world = Matrix4x4.Identity;

        BrowserPointer.TryHitPlane(in world, new Vector3(0f, 0f, 5f), Vector3.UnitZ, Width, PixelWidth, PixelHeight, true, out _, out _).Should().BeFalse("the plane is behind the ray");
        BrowserPointer.TryHitPlane(in world, new Vector3(0f, 0f, 5f), Vector3.UnitX, Width, PixelWidth, PixelHeight, true, out _, out _).Should().BeFalse();
    }

    [Fact]
    public void ATurnedScaledMovedScreen_StillMapsItsPixels()
    {
        var world = Matrix4x4.CreateScale(2f) * Matrix4x4.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f) * Matrix4x4.CreateTranslation(10f, 1f, -3f);
        var height = Width * PixelHeight / PixelWidth;

        // The screen's top-left corner in the world, seen from where its +Z axis now points (+X after the turn... the page faces world -X).
        var topLeftLocal = new Vector3(-Width / 2f, height / 2f, 0f);
        var topLeftWorld = Vector3.Transform(topLeftLocal, world);
        var facing = Vector3.TransformNormal(Vector3.UnitZ, world);
        var eye = topLeftWorld + Vector3.Normalize(facing) * 4f;

        BrowserPointer.TryHitPlane(in world, eye, -Vector3.Normalize(facing), Width, PixelWidth, PixelHeight, true, out var distance, out var pixel).Should().BeTrue();
        distance.Should().BeApproximately(4f, 1e-3f);
        pixel.X.Should().BeApproximately(0f, 0.5f);
        pixel.Y.Should().BeApproximately(0f, 0.5f);
    }

    [Fact]
    public void TheScreenMesh_HasItsTopLeftPixel_AtTheTopLeftCorner()
    {
        var mesh = BrowserSurface.ScreenMesh(3f, 1.5f);

        mesh.Vertices.Should().HaveCount(4);
        mesh.Vertices[0].Position.Should().Be(new Vector3(-1.5f, 0.75f, 0f));
        mesh.Vertices[0].Uv.Should().Be(Vector2.Zero);
        mesh.Vertices[2].Position.Should().Be(new Vector3(1.5f, -0.75f, 0f));
        mesh.Vertices[2].Uv.Should().Be(Vector2.One);
        mesh.Indices.Should().HaveCount(6);
    }
}
