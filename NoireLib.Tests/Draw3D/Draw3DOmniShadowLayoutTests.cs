using FluentAssertions;
using NoireLib.Draw3D.Core;
using System;
using System.Numerics;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// Locks the layout Draw3D lights' shadow maps share with the game's: the face its index table names (g + 2b + 3a), the
/// four frustums rebuilt from that table, and g_OmniShadowParam taking a point from view space into its face of the
/// atlas, as the game's mask shader reads it.
/// </summary>
public unsafe class Draw3DOmniShadowLayoutTests
{
    private static readonly Vector3[] Tetrahedron =
    [
        Vector3.Normalize(new Vector3(1f, 1f, 1f)),
        Vector3.Normalize(new Vector3(1f, -1f, -1f)),
        Vector3.Normalize(new Vector3(-1f, 1f, -1f)),
        Vector3.Normalize(new Vector3(-1f, -1f, 1f)),
    ];

    private const int TableSize = 32;

    // A table as the game's would hold it: each texel names the face whose axis its direction is nearest.
    private static byte[] TetrahedronTable()
    {
        var faces = new byte[6 * TableSize * TableSize];
        for (var cube = 0; cube < 6; cube++)
        {
            for (var y = 0; y < TableSize; y++)
            {
                for (var x = 0; x < TableSize; x++)
                {
                    var direction = OmniShadowLayout.CubeDirection(cube, (x + 0.5f) / TableSize, (y + 0.5f) / TableSize);
                    var best = 0;
                    for (var face = 1; face < 4; face++)
                    {
                        if (Vector3.Dot(direction, Tetrahedron[face]) > Vector3.Dot(direction, Tetrahedron[best]))
                            best = face;
                    }

                    faces[((cube * TableSize) + y) * TableSize + x] = (byte)best;
                }
            }
        }

        return faces;
    }

    private static OmniShadowLayout Layout(bool reversed = false)
        => OmniShadowLayout.FromIndexTable(TetrahedronTable(), TableSize, TableSize, 512, reversed, out var failure)
           ?? throw new InvalidOperationException(failure);

    [Fact]
    public void IndexTable_NamesTheFaceAsGPlusTwoBPlusThreeA()
    {
        OmniShadowLayout.FaceOf(0f, 0f, 0f).Should().Be(0);
        OmniShadowLayout.FaceOf(1f, 0f, 0f).Should().Be(1);
        OmniShadowLayout.FaceOf(0f, 1f, 0f).Should().Be(2);
        OmniShadowLayout.FaceOf(0f, 0f, 1f).Should().Be(3);
        OmniShadowLayout.FaceOf(1f, 1f, 0f).Should().Be(3);
        OmniShadowLayout.FaceOf(1f, 1f, 1f).Should().Be(OmniShadowLayout.NoFace);
    }

    [Fact]
    public void CubeDirection_FollowsDirect3DFaceOrder()
    {
        OmniShadowLayout.CubeDirection(0, 0.5f, 0.5f).Should().Be(Vector3.UnitX);
        OmniShadowLayout.CubeDirection(1, 0.5f, 0.5f).Should().Be(-Vector3.UnitX);
        OmniShadowLayout.CubeDirection(2, 0.5f, 0.5f).Should().Be(Vector3.UnitY);
        OmniShadowLayout.CubeDirection(3, 0.5f, 0.5f).Should().Be(-Vector3.UnitY);
        OmniShadowLayout.CubeDirection(4, 0.5f, 0.5f).Should().Be(Vector3.UnitZ);
        OmniShadowLayout.CubeDirection(5, 0.5f, 0.5f).Should().Be(-Vector3.UnitZ);

        // +X face: u runs toward -Z, v toward -Y.
        var corner = OmniShadowLayout.CubeDirection(0, 1f, 1f);
        corner.Z.Should().BeLessThan(0f);
        corner.Y.Should().BeLessThan(0f);
    }

    [Fact]
    public void Layout_RebuildsEachFaceAroundItsDirections()
    {
        var layout = Layout();
        for (var face = 0; face < 4; face++)
            Vector3.Dot(layout.Axis(face), Tetrahedron[face]).Should().BeGreaterThan(0.999f);
    }

    [Fact]
    public void Layout_HoldsEveryDirectionOfAFaceInsideItsFrustum()
    {
        var layout = Layout();
        var table = TetrahedronTable();
        for (var cube = 0; cube < 6; cube++)
        {
            for (var y = 0; y < TableSize; y++)
            {
                for (var x = 0; x < TableSize; x++)
                {
                    var face = table[((cube * TableSize) + y) * TableSize + x];
                    var direction = OmniShadowLayout.CubeDirection(cube, (x + 0.5f) / TableSize, (y + 0.5f) / TableSize);
                    var clip = Vector4.Transform(new Vector4(direction * 3f, 1f), layout.LightToClip(face, 0.05f, 10f));
                    MathF.Abs(clip.X / clip.W).Should().BeLessThan(1f);
                    MathF.Abs(clip.Y / clip.W).Should().BeLessThan(1f);
                }
            }
        }
    }

    [Fact]
    public void Depth_RunsFromNearToFar_OrBackWhenReversed()
    {
        foreach (var reversed in new[] { false, true })
        {
            var layout = Layout(reversed);
            var axis = layout.Axis(2);
            var near = Vector4.Transform(new Vector4(axis * 0.05f, 1f), layout.LightToClip(2, 0.05f, 8f));
            var far = Vector4.Transform(new Vector4(axis * 8f, 1f), layout.LightToClip(2, 0.05f, 8f));
            (near.Z / near.W).Should().BeApproximately(reversed ? 1f : 0f, 1e-4f);
            (far.Z / far.W).Should().BeApproximately(reversed ? 0f : 1f, 1e-4f);
            layout.ClearDepth.Should().Be(reversed ? 0f : 1f);
        }
    }

    [Fact]
    public void Atlas_PutsTheFacesTwoByTwo()
    {
        var layout = Layout();
        layout.AtlasSize.Should().Be(1024);
        for (var face = 0; face < 4; face++)
        {
            layout.CellOrigin(face).Should().Be(((face % 2) * 512, (face / 2) * 512));

            // A face's centre lands on its cell's centre, its corners on its rectangle's edges.
            var centre = Vector4.Transform(new Vector4(0f, 0f, 0.5f, 1f), OmniShadowLayout.ClipToAtlas(face));
            centre.X.Should().BeApproximately((face % 2) * 0.5f + 0.25f, 1e-6f);
            centre.Y.Should().BeApproximately((face / 2) * 0.5f + 0.25f, 1e-6f);
            var topLeft = Vector4.Transform(new Vector4(-1f, 1f, 0.5f, 1f), OmniShadowLayout.ClipToAtlas(face));
            var rectangle = layout.AtlasRectangle(face);
            topLeft.X.Should().BeApproximately(rectangle.X - 0.5f / 1024f, 1e-6f);
            topLeft.Y.Should().BeApproximately(rectangle.Y - 0.5f / 1024f, 1e-6f);
        }
    }

    [Fact]
    public void FaceSize_IsTheRectanglesTexelSpan()
    {
        OmniShadowLayout.FaceSizeOf(new Vector4(0.5f / 1024f, 0f, 511.5f / 1024f, 0.25f), 1024, 4096).Should().Be(1024);
        OmniShadowLayout.FaceSizeOf(new Vector4(0f, 0f, 511f / 2048f, 511f / 2048f), 2048, 2048).Should().Be(512);
        OmniShadowLayout.FaceSizeOf(Vector4.Zero, 1024, 1024).Should().Be(0);
    }

    [Fact]
    public void OmniParam_TakesAViewSpacePointIntoItsFaceOfTheAtlas()
    {
        var layout = Layout();
        var light = new Vector3(4f, 1f, -2f);
        var view = Matrix4x4.CreateLookAt(new Vector3(0f, 2f, 6f), light, Vector3.UnitY);
        Matrix4x4.Invert(view, out var inverseView);
        var worldToClip = new Matrix4x4[4];
        for (var face = 0; face < 4; face++)
            worldToClip[face] = Matrix4x4.CreateTranslation(-light) * layout.LightToClip(face, 0.05f, 10f);

        var data = default(OmniShadowParamData);
        GameLightInject.FillOmni(data.Values, layout, worldToClip, in inverseView);
        var p = data.Values;

        var world = light + (layout.Axis(3) * 2f);
        var viewPoint = new Vector4(Vector3.Transform(world, view), 1f);
        for (var map = 0; map < 2; map++)
        {
            var at = map * 84;
            float Row(int r) => (p[at + 48 + r * 4] * viewPoint.X) + (p[at + 48 + r * 4 + 1] * viewPoint.Y) + (p[at + 48 + r * 4 + 2] * viewPoint.Z) + p[at + 48 + r * 4 + 3];
            var u = Row(0) / Row(3);
            var v = Row(1) / Row(3);
            var rectangle = new Vector4(p[at + 68 + 12], p[at + 68 + 13], p[at + 68 + 14], p[at + 68 + 15]);
            u.Should().BeInRange(rectangle.X, rectangle.Z);
            v.Should().BeInRange(rectangle.Y, rectangle.W);
            p[at + 64].Should().Be(1024f);
        }

        sizeof(OmniShadowParamData).Should().Be(672, "g_OmniShadowParam[2] is 672 bytes");
    }

    [Fact]
    public void LampAgreement_HoldsForTheTableAsReadAndNotForAnotherReading()
    {
        var layout = Layout();
        var light = new Vector3(4f, 1f, -2f);
        var view = Matrix4x4.CreateLookAt(new Vector3(0f, 2f, 6f), light, Vector3.UnitY);
        Matrix4x4.Invert(view, out var inverseView);
        var worldToClip = new Matrix4x4[4];
        for (var face = 0; face < 4; face++)
            worldToClip[face] = Matrix4x4.CreateTranslation(-light) * layout.LightToClip(face, 0.05f, 10f);

        var omni = default(OmniShadowParamData);
        GameLightInject.FillOmni(omni.Values, layout, worldToClip, in inverseView);
        var lightParam = GameLightInject.Fill(new GameLightInject.Item(light, Vector3.One, 1f, 10f, 1f, true), in view);
        var omniValues = new ReadOnlySpan<float>(omni.Values, OmniShadowParamData.Floats).ToArray();
        var lightValues = new ReadOnlySpan<float>(lightParam.Values, LightParamData.Floats).ToArray();

        var table = TetrahedronTable();
        OmniShadowLayout.AgreementWithLamp(table, TableSize, TableSize, omniValues, lightValues).Should().BeGreaterThan(0.999f);

        var shuffled = new byte[table.Length];
        for (var i = 0; i < table.Length; i++)
            shuffled[i] = (byte)((table[i] + 1) % 4);
        OmniShadowLayout.AgreementWithLamp(shuffled, TableSize, TableSize, omniValues, lightValues).Should().BeLessThan(0.5f);
    }

    [Fact]
    public void CharacterPackages_AreBodiesClothesHairAndEyes()
    {
        GameCharacterShaders.IsCharacterPackage("skin.shpk").Should().BeTrue();
        GameCharacterShaders.IsCharacterPackage("hair.shpk").Should().BeTrue();
        GameCharacterShaders.IsCharacterPackage("iris.shpk").Should().BeTrue();
        GameCharacterShaders.IsCharacterPackage("characterlegacy.shpk").Should().BeTrue();
        GameCharacterShaders.IsCharacterPackage("characterocclusion.shpk").Should().BeFalse();
        GameCharacterShaders.IsCharacterPackage("characterglass.shpk").Should().BeFalse();
        GameCharacterShaders.IsCharacterPackage("bg.shpk").Should().BeFalse();
    }
}
