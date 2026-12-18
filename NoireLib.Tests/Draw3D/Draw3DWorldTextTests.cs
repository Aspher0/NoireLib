using FluentAssertions;
using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Scene;
using NoireLib.Draw3D.Text;
using NoireLib.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// World text from laid-out glyphs to quads: a line is one unit high whatever the font's size, the layers stack
/// shadow then outline then fill, and a text turned to the camera reads left to right and stands upright.
/// </summary>
public class Draw3DWorldTextTests
{
    // Two glyphs on one line and one on the next, in a font 20 pixels high.
    private static GlyphLayout TwoLines()
    {
        var layout = new GlyphLayout { LineHeight = 20f };
        layout.Pages.Add(1);
        layout.Glyphs.Add(new LaidGlyph { X0 = 0f, Y0 = 4f, X1 = 10f, Y1 = 18f, Uv0 = new Vector2(0.1f, 0.2f), Uv1 = new Vector2(0.3f, 0.4f), Line = 0 });
        layout.Glyphs.Add(new LaidGlyph { X0 = 12f, Y0 = 4f, X1 = 22f, Y1 = 18f, Uv0 = new Vector2(0.5f, 0.2f), Uv1 = new Vector2(0.7f, 0.4f), Line = 0 });
        layout.Glyphs.Add(new LaidGlyph { X0 = 0f, Y0 = 24f, X1 = 10f, Y1 = 38f, Uv0 = new Vector2(0.1f, 0.6f), Uv1 = new Vector2(0.3f, 0.8f), Line = 1 });
        layout.LineWidths.Add(24f);
        layout.LineWidths.Add(12f);
        return layout;
    }

    private static (List<Vertex3D> Vertices, List<uint> Indices) Build(GlyphLayout layout, WorldTextStyle style, int page = 0)
    {
        var vertices = new List<Vertex3D>();
        var indices = new List<uint>();
        WorldTextMesh.Build(layout, page, style, vertices, indices);
        indices.Should().OnlyContain(i => i < vertices.Count);
        return (vertices, indices);
    }

    private static readonly WorldTextStyle Plain = new() { OutlineColor = default, ShadowColor = default };

    [Fact]
    public void ALine_IsOneUnitHigh_WhateverTheFontSize()
    {
        var (vertices, indices) = Build(TwoLines(), Plain with { Align = TextAlign.Left });

        vertices.Should().HaveCount(12);
        indices.Should().HaveCount(18);

        // The first glyph: 10 of 20 pixels wide, from 4 to 18 pixels below the top of a block two lines high.
        vertices[0].Position.X.Should().BeApproximately(0f, 1e-5f);
        vertices[1].Position.X.Should().BeApproximately(0.5f, 1e-5f);
        vertices[0].Position.Y.Should().BeApproximately(1f - 0.2f, 1e-5f);
        vertices[2].Position.Y.Should().BeApproximately(1f - 0.9f, 1e-5f);
        vertices[0].Uv.Should().Be(new Vector2(0.1f, 0.2f));
        vertices[2].Uv.Should().Be(new Vector2(0.3f, 0.4f));

        // The second line sits one line height lower.
        vertices[8].Position.Y.Should().BeApproximately(vertices[0].Position.Y - 1f, 1e-5f);
    }

    [Fact]
    public void Alignment_PlacesEachLineByItsOwnWidth()
    {
        var centred = Build(TwoLines(), Plain).Vertices;
        var right = Build(TwoLines(), Plain with { Align = TextAlign.Right }).Vertices;

        // Line widths are 1.2 and 0.6 units.
        centred[0].Position.X.Should().BeApproximately(-0.6f, 1e-5f);
        centred[8].Position.X.Should().BeApproximately(-0.3f, 1e-5f);
        right[0].Position.X.Should().BeApproximately(-1.2f, 1e-5f);
        right[8].Position.X.Should().BeApproximately(-0.6f, 1e-5f);
    }

    [Fact]
    public void LineSpacing_StretchesTheDistanceBetweenLines()
    {
        var vertices = Build(TwoLines(), Plain with { LineSpacing = 1.5f }).Vertices;

        (vertices[0].Position.Y - vertices[8].Position.Y).Should().BeApproximately(1.5f, 1e-5f);
    }

    [Fact]
    public void Layers_StackShadowThenOutlineThenFill()
    {
        var shadow = new Vector4(0f, 0f, 0f, 0.5f);
        var outline = new Vector4(0f, 0f, 1f, 1f);
        var fill = new Vector4(1f, 1f, 0f, 1f);
        var style = new WorldTextStyle { Color = fill, OutlineColor = outline, OutlineWidth = 0.05f, ShadowColor = shadow };

        var (vertices, indices) = Build(TwoLines(), style);

        WorldTextMesh.QuadsPerGlyph(style).Should().Be(10);
        vertices.Should().HaveCount(3 * 10 * 4);
        indices.Should().HaveCount(3 * 10 * 6);
        vertices.Take(12).Should().OnlyContain(v => v.Color == shadow);
        vertices.Skip(12).Take(96).Should().OnlyContain(v => v.Color == outline);
        vertices.Skip(108).Should().OnlyContain(v => v.Color == fill);
    }

    [Fact]
    public void AnOutlineWithoutAlphaOrWidth_IsNotLaid()
    {
        WorldTextMesh.QuadsPerGlyph(new WorldTextStyle { OutlineColor = default }).Should().Be(1);
        WorldTextMesh.QuadsPerGlyph(new WorldTextStyle { OutlineWidth = 0f }).Should().Be(1);
        Build(TwoLines(), new WorldTextStyle { OutlineWidth = 0f }).Vertices.Should().HaveCount(12);
    }

    [Fact]
    public void EachAtlasPage_GetsItsOwnGlyphs()
    {
        var layout = TwoLines();
        layout.Pages.Add(2);
        var moved = layout.Glyphs[2];
        moved.Page = 1;
        layout.Glyphs[2] = moved;

        Build(layout, Plain, page: 0).Vertices.Should().HaveCount(8);
        Build(layout, Plain, page: 1).Vertices.Should().HaveCount(4);
    }

    [Fact]
    public void AGlyphWithItsOwnColors_KeepsThemInTheFill()
    {
        var layout = TwoLines();
        var emoji = layout.Glyphs[0];
        emoji.Colored = true;
        layout.Glyphs[0] = emoji;

        var vertices = Build(layout, Plain with { Color = new Vector4(1f, 0f, 0f, 0.5f) }).Vertices;

        vertices[0].Color.Should().Be(new Vector4(1f, 1f, 1f, 0.5f));
        vertices[4].Color.Should().Be(new Vector4(1f, 0f, 0f, 0.5f));
    }

    [Fact]
    public void Facing_TurnsTheTextsAxesOntoTheScreens()
    {
        var right = Vector3.Normalize(new Vector3(1f, 0f, -1f));
        var up = Vector3.Normalize(new Vector3(0.5f, 1f, 0.5f));

        var rotation = WorldTextMesh.Facing(TextFacing.Camera, right, up);

        Vector3.Distance(Vector3.Transform(Vector3.UnitX, rotation), right).Should().BeLessThan(1e-4f);
        Vector3.Distance(Vector3.Transform(Vector3.UnitY, rotation), up).Should().BeLessThan(1e-4f);
    }

    [Fact]
    public void UprightFacing_KeepsTheTextVertical()
    {
        var right = Vector3.Normalize(new Vector3(1f, 0.4f, -1f));
        var up = Vector3.Normalize(new Vector3(0.5f, 1f, 0.5f));

        var rotation = WorldTextMesh.Facing(TextFacing.CameraUpright, right, up);

        Vector3.Distance(Vector3.Transform(Vector3.UnitY, rotation), Vector3.UnitY).Should().BeLessThan(1e-4f);
        Vector3.Transform(Vector3.UnitX, rotation).Y.Should().BeApproximately(0f, 1e-4f);
    }

    [Fact]
    public void AFlyText_PopsRisesAndFades()
    {
        var options = new FlyTextOptions { Duration = 2f, Velocity = new Vector3(0f, 1f, 0f), Gravity = new Vector3(0f, -1f, 0f), FadeIn = 0.1f, FadeOut = 0.5f, PopScale = 2f, PopDuration = 0.2f };

        WorldTextMesh.Fly(options, 0f, out var start, out var born, out var popped);
        start.Should().Be(Vector3.Zero);
        born.Should().Be(0f);
        popped.Should().BeApproximately(2f, 1e-5f);

        WorldTextMesh.Fly(options, 1f, out var mid, out var shown, out var settled);
        mid.Y.Should().BeApproximately(0.5f, 1e-5f, "one unit risen, half a unit fallen back");
        shown.Should().Be(1f);
        settled.Should().BeApproximately(1f, 1e-5f);

        WorldTextMesh.Fly(options, 1.75f, out _, out var fading, out _);
        fading.Should().BeApproximately(0.5f, 1e-5f);

        WorldTextMesh.Fly(options, 5f, out _, out var gone, out _);
        gone.Should().Be(0f);
    }

    [Fact]
    public void ATextNode_DrawsWithItsSizeAndFacing_AndKeepsItsPoseForTheGizmo()
    {
        var node = new Scene3D("test").CreateNode("label").At(new Vector3(3f, 2f, 1f));
        var turned = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);

        Matrix4x4 draw;
        lock (Scene3D.GraphLock)
        {
            node.FacingActive = true;
            node.FacingRotation = turned;
            node.FacingScale = 0.5f;
            draw = node.ResolveDrawWorld();
        }

        draw.Translation.Should().Be(new Vector3(3f, 2f, 1f));
        Vector3.Distance(Vector3.TransformNormal(Vector3.UnitX, draw), Vector3.Transform(Vector3.UnitX, turned) * 0.5f).Should().BeLessThan(1e-4f);

        // What the gizmo reads and writes back is the node's own pose, untouched by the facing.
        var pose = node.WorldMatrix;
        pose.Translation.Should().Be(new Vector3(3f, 2f, 1f));
        Vector3.TransformNormal(Vector3.UnitX, pose).Should().Be(Vector3.UnitX);
        node.LocalScale.Should().Be(Vector3.One);
    }

    [Fact]
    public void ATextsPage_DrawsWithItsOwnersMatrix()
    {
        var node = new Scene3D("test").CreateNode("label").At(new Vector3(3f, 2f, 1f));
        SceneNode page;
        Matrix4x4 owner, child;
        lock (Scene3D.GraphLock)
        {
            page = node.CreateChild("page");
            node.TextPages.Add(page);
            node.FacingScale = 2f;
            owner = node.ResolveDrawWorld();
            child = page.ResolveDrawWorld();
        }

        child.Should().Be(owner);
    }

    [Fact]
    public void TheAtlasStep_IsNeverSmallerThanTheTextOnScreen()
    {
        NoireGlyphSource.StepFor(10f, 0f).Should().Be(16f);
        NoireGlyphSource.StepFor(16f, 0f).Should().Be(16f);
        NoireGlyphSource.StepFor(17f, 0f).Should().Be(24f);
        NoireGlyphSource.StepFor(70f, 0f).Should().Be(96f);
        NoireGlyphSource.StepFor(500f, 0f).Should().Be(128f);
    }

    [Fact]
    public void TheAtlasStep_IsKeptWhileItStillCoversTheText()
    {
        // 30 px in a 48 px atlas: kept. 20 px: too small a text for it, down to 24.
        NoireGlyphSource.StepFor(30f, 48f).Should().Be(48f);
        NoireGlyphSource.StepFor(20f, 48f).Should().Be(24f);
        NoireGlyphSource.StepFor(49f, 48f).Should().Be(64f);
    }

    [Fact]
    public void Defaults_AreTheDalamudFontFacingTheCamera()
    {
        var style = new WorldTextStyle();

        style.Font.Should().Be(TextFont.Dalamud);
        style.Facing.Should().Be(TextFacing.Camera);
        style.Occluded.Should().BeTrue();
        new FlyTextOptions().Duration.Should().BeGreaterThan(0f);
    }
}
