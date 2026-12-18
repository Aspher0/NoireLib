using FluentAssertions;
using NoireLib.Draw3D.Assets;
using NoireLib.Draw3D.Core;
using NoireLib.Draw3D.Scene;
using System.Numerics;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// The pure halves of three fixes: grayscale images expanding to four channels instead of sampling as red, the
/// occlusion test box growing by its margin whatever the object's scale, and a model copy keeping its shape.
/// </summary>
public class Draw3DCullingAndTextureTests
{
    [Fact]
    public void Grayscale_ExpandsToEveryColorChannel_AndHonoursThePitch()
    {
        // Two pixels per row, stored with one byte of row padding.
        byte[] data = [10, 200, 99, 30, 40, 99];

        var rgba = TextureLoader.ExpandToRgba(data, width: 2, height: 2, pitch: 3, TextureLoader.FormatR8);

        rgba.Should().Equal(10, 10, 10, 255, 200, 200, 200, 255, 30, 30, 30, 255, 40, 40, 40, 255);
    }

    [Fact]
    public void GrayWithAlpha_And_AlphaOnly_KeepTheirAlpha()
    {
        TextureLoader.ExpandToRgba([80, 128], 1, 1, 2, TextureLoader.FormatR8G8)
            .Should().Equal(80, 80, 80, 128);
        TextureLoader.ExpandToRgba([64], 1, 1, 1, TextureLoader.FormatA8)
            .Should().Equal(255, 255, 255, 64);
        TextureLoader.ExpandToRgba([0x34, 0x12], 1, 1, 2, TextureLoader.FormatR16)
            .Should().Equal(0x12, 0x12, 0x12, 255);
    }

    [Fact]
    public void Expand_RefusesColorFormats_AndShortBuffers()
    {
        TextureLoader.IsSingleChannel(28).Should().BeFalse();
        TextureLoader.IsSingleChannel(87).Should().BeFalse();
        TextureLoader.ExpandToRgba(new byte[16], 2, 2, 8, 28).Should().BeNull();
        TextureLoader.ExpandToRgba(new byte[3], 2, 2, 2, TextureLoader.FormatR8).Should().BeNull();
    }

    [Fact]
    public void Inflate_AddsTheMarginOnEverySide_WhateverTheScale()
    {
        var box = Matrix4x4.CreateScale(2f, 10f, 0.5f) * Matrix4x4.CreateRotationY(0.7f) * Matrix4x4.CreateTranslation(5f, 1f, -3f);

        var grown = OcclusionCuller.Inflate(in box, margin: 1f);

        new Vector3(grown.M11, grown.M12, grown.M13).Length().Should().BeApproximately(4f, 1e-4f);
        new Vector3(grown.M21, grown.M22, grown.M23).Length().Should().BeApproximately(12f, 1e-4f);
        new Vector3(grown.M31, grown.M32, grown.M33).Length().Should().BeApproximately(2.5f, 1e-4f);
        grown.Translation.Should().Be(box.Translation);
    }

    [Fact]
    public void InsideUnitCube_IsTheHalfExtentBox()
    {
        OcclusionCuller.IsInsideUnitCube(new Vector3(0.5f, -0.5f, 0.2f)).Should().BeTrue();
        OcclusionCuller.IsInsideUnitCube(new Vector3(0.51f, 0f, 0f)).Should().BeFalse();
    }

    [Fact]
    public void Clone_KeepsTheShape_AndStaysDetached()
    {
        var scene = new Scene3D("test");
        var root = scene.CreateNode("car");
        root.CullAsGroup = true;
        root.LocalPosition = new Vector3(1f, 2f, 3f);
        var wheel = root.CreateChild("wheel");
        wheel.LocalScale = new Vector3(2f);
        wheel.CreateChild("cap").Visible = false;

        SceneNode copy;
        lock (Scene3D.GraphLock)
            copy = root.CloneSubtreeDetached();

        copy.Scene.Should().BeNull();
        copy.Name.Should().Be("car");
        copy.CullAsGroup.Should().BeTrue();
        copy.LocalPosition.Should().Be(new Vector3(1f, 2f, 3f));
        copy.Children.Should().ContainSingle();
        copy.Children[0].LocalScale.Should().Be(new Vector3(2f));
        copy.Children[0].Parent.Should().BeSameAs(copy);
        copy.Children[0].Children.Should().ContainSingle().Which.Visible.Should().BeFalse();
        scene.NodeCount.Should().Be(3, "the copy is not part of the scene until it is attached");
    }

    [Fact]
    public void ANodeWithoutMeshes_HasNoBounds()
    {
        var scene = new Scene3D("test");
        var root = scene.CreateNode("empty");
        root.CreateChild("child");

        root.TryGetWorldBounds(out _).Should().BeFalse();
    }
}
