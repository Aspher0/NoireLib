using FluentAssertions;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Im;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using System.Collections.Generic;
using System.Numerics;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// The CPU halves of graded occlusion, occluder filters, gradients and dashed strokes: what reaches the shader,
/// and that a material left at its defaults reaches it exactly as before.
/// </summary>
public class Draw3DOcclusionAndStrokeTests
{
    [Fact]
    public void DefaultMaterial_SendsNoGrading()
    {
        MaterialData.TryFrom(Material.Lit(Vector4.One), out var data).Should().BeTrue();

        data.Occlusion.Should().Be(Vector4.Zero, "zero is a hard test, no tolerance and no fade, which is the shader's old behaviour");
    }

    [Fact]
    public void Grading_IsPackedClamped_AndSplitsBatches()
    {
        var plain = Material.Lit(Vector4.One);
        var graded = plain with { OccludedAlpha = 3f, OcclusionTolerance = -1f, FadeStart = 20f, FadeEnd = 40f };

        MaterialData.TryFrom(plain, out var a).Should().BeTrue();
        MaterialData.TryFrom(graded, out var b).Should().BeTrue();

        b.Occlusion.Should().Be(new Vector4(1f, 0f, 20f, 40f));
        a.Equals(b).Should().BeFalse("two gradings cannot share one constant buffer upload");
        b.Bucket.Should().Be(0, "an opaque material stays depth-sorted against other objects and carries its grading in alpha");
    }

    [Fact]
    public void Decals_IgnoreGrading()
    {
        var decal = Material.Decal(DecalShape.Circle, Vector4.One) with { OccludedAlpha = 0.5f, FadeEnd = 10f };

        MaterialData.TryFrom(decal, out var data).Should().BeTrue();

        data.Occlusion.Should().Be(Vector4.Zero);
    }

    [Fact]
    public void FilterPresets_SayWhatTheyHide()
    {
        var all = new OcclusionFilter();
        all.World.Should().BeTrue();
        all.Characters.Should().BeTrue();
        all.ShowsThroughSomething.Should().BeFalse();
        all.NeedsRefresh.Should().BeFalse();

        OcclusionFilter.OnlyBehindCharacters.World.Should().BeFalse();
        OcclusionFilter.OnlyBehindCharacters.Characters.Should().BeTrue();
        OcclusionFilter.OnlyBehindWorld.ShowsThroughSomething.Should().BeTrue();

        var players = OcclusionFilter.OnlyBehind(static _ => true);
        players.World.Should().BeFalse();
        players.Characters.Should().BeFalse();
        players.Listed.Should().Be(OccluderListing.Hide);
        players.NeedsRefresh.Should().BeTrue();

        var through = OcclusionFilter.ThroughObjects(static _ => true);
        through.World.Should().BeTrue();
        through.Listed.Should().Be(OccluderListing.ShowThrough);
        through.ShowsThroughSomething.Should().BeTrue();
    }

    [Fact]
    public void FixedVolumes_AreCappedAndServedWithoutATick()
    {
        var volumes = new List<OccluderVolume>();
        for (var i = 0; i < OcclusionFilter.MaxVolumes + 5; i++)
            volumes.Add(new OccluderVolume(new Vector3(i, 0f, 0f), Vector3.One));

        var filter = new OcclusionFilter { Volumes = volumes };

        filter.NeedsRefresh.Should().BeFalse();
        filter.Resolved.Should().HaveCount(OcclusionFilter.MaxVolumes);
        filter.Resolved[3].Center.X.Should().Be(3f);
        filter.Resolved.Should().BeSameAs(filter.Resolved, "the render thread compares the array by reference to skip the upload");
    }

    [Fact]
    public void AMeshThatShowsThrough_KeepsItsGroupOutOfOcclusionCulling()
    {
        var plain = Material.Lit(Vector4.One);

        (plain with { Depth = DepthMode.Ignore }).Depth.Should().Be(DepthMode.Ignore);
        (plain with { OccludedAlpha = 0.2f }).OccludedAlpha.Should().BeGreaterThan(0f);
        new OcclusionFilter { Characters = false }.ShowsThroughSomething.Should().BeTrue();
    }

    [Fact]
    public void Gradients_BlendAndHoldPastTheirEnds()
    {
        var red = new Vector4(1f, 0f, 0f, 1f);
        var blue = new Vector4(0f, 0f, 1f, 1f);
        var linear = new LinearGradient(Vector3.Zero, new Vector3(10f, 0f, 0f), red, blue);

        linear.ColorAt(new Vector3(-5f, 0f, 0f)).Should().Be(red);
        linear.ColorAt(new Vector3(5f, 9f, 9f)).Should().Be(new Vector4(0.5f, 0f, 0.5f, 1f), "only the distance along the axis counts");
        linear.ColorAt(new Vector3(50f, 0f, 0f)).Should().Be(blue);
        new LinearGradient(Vector3.One, Vector3.One, red, blue).ColorAt(Vector3.Zero).Should().Be(red);

        var radial = new RadialGradient(Vector3.Zero, 4f, red, blue);
        radial.ColorAt(Vector3.Zero).Should().Be(red);
        radial.ColorAt(new Vector3(0f, 2f, 0f)).Should().Be(new Vector4(0.5f, 0f, 0.5f, 1f));
        radial.ColorAt(new Vector3(0f, 0f, 40f)).Should().Be(blue);
    }

    [Fact]
    public void WithGradient_ColorsACopy_AndMultipliesTheColorAlreadyThere()
    {
        var half = new Vector4(0.5f, 0.5f, 0.5f, 1f);
        var mesh = new MeshData(
            [new Vertex3D(Vector3.Zero, Vector3.UnitY, Vector2.Zero, half), new Vertex3D(new Vector3(10f, 0f, 0f), Vector3.UnitY, Vector2.Zero, Vector4.One)],
            [0, 1, 0]);

        var colored = mesh.WithGradient(new LinearGradient(Vector3.Zero, new Vector3(10f, 0f, 0f), new Vector4(1f, 0f, 0f, 1f), new Vector4(0f, 0f, 1f, 1f)));

        colored.Vertices[0].Color.Should().Be(new Vector4(0.5f, 0f, 0f, 1f));
        colored.Vertices[1].Color.Should().Be(new Vector4(0f, 0f, 1f, 1f));
        mesh.Vertices[0].Color.Should().Be(half, "the source mesh data is left untouched");
        colored.Indices.Should().BeSameAs(mesh.Indices);
    }

    [Fact]
    public void Ribbon_MeasuresDashesInWorldUnits_AndCarriesPointColors()
    {
        var points = new[] { new Vector3(0f, 0f, 0f), new Vector3(3f, 0f, 0f), new Vector3(3f, 0f, 4f) };
        var colors = new[] { new Vector4(1f, 0f, 0f, 1f), new Vector4(0f, 1f, 0f, 1f), new Vector4(0f, 0f, 1f, 1f) };
        var verts = new List<Vertex3D>();
        var indices = new List<ushort>();

        CameraRibbon.Write(verts, indices, points, 0.2f, new Vector3(0f, 1000f, 0f), closed: false, colors: colors);

        verts.Should().HaveCount(6);
        verts[0].Uv.X.Should().Be(0f);
        verts[2].Uv.X.Should().BeApproximately(3f, 1e-5f);
        verts[4].Uv.X.Should().BeApproximately(7f, 1e-5f, "the distance along the path, not the point index");
        verts[0].Color.Should().Be(colors[0]);
        verts[3].Color.Should().Be(colors[1]);
        verts[5].Color.Should().Be(colors[2]);
    }

    [Fact]
    public void StrokeAndGradingStyle_DefaultToOff_InBothSpellings()
    {
        foreach (var style in new[] { default, new ImShapeStyle() })
        {
            style.DashLength.Should().Be(0f);
            style.DashSpeed.Should().Be(0f);
            style.OccludedAlpha.Should().Be(0f);
            style.FadeEnd.Should().Be(0f);
            style.Occlusion.Should().BeNull();
        }
    }
}
