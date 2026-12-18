using System;
using FluentAssertions;
using NoireLib.Draw3D.Core;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Scene;
using System.Collections.Generic;
using System.Numerics;
using TerraFX.Interop.DirectX;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// Locks Draw3D lights: the parameters a light keeps, and the game's g_LightParam they fill (layout read from the
/// pointlighting shader's reflection: position in view space at float 0, diffuse at 8, specular at 12, attenuation at
/// 16, clip box at 20 and 24, its view-to-light matrix at 52, fades at 96 and 97).
/// </summary>
public unsafe class Draw3DSceneLightTests
{
    [Fact]
    public void Light_KeepsItsParametersInRange()
    {
        var light = new SceneLight { Intensity = -1f, Range = 0f, Specular = -2f };
        light.Intensity.Should().Be(0f);
        light.Range.Should().Be(SceneLight.MinRange);
        light.Specular.Should().Be(0f);
    }

    [Fact]
    public void LightParam_HoldsTheViewSpacePosition_TheColoursAndTheRange()
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(0f, 0f, 5f), Vector3.Zero, Vector3.UnitY);
        var item = new GameLightInject.Item(new Vector3(1f, 2f, 0f), new Vector3(1f, 0.5f, 0.25f), Intensity: 3f, Range: 4f, Specular: 0.5f);
        var data = GameLightInject.Fill(in item, in view);
        var p = data.Values;

        var expected = Vector3.Transform(item.Position, view);
        p[0].Should().BeApproximately(expected.X, 1e-5f);
        p[1].Should().BeApproximately(expected.Y, 1e-5f);
        p[2].Should().BeApproximately(expected.Z, 1e-5f);

        p[8].Should().Be(1f);
        p[9].Should().Be(0.5f);
        p[10].Should().Be(0.25f);
        p[12].Should().Be(0.5f);
        p[13].Should().Be(0.25f);

        // m_Attenuation: z = 1 / range squared, w = intensity.
        p[18].Should().BeApproximately(1f / 16f, 1e-6f);
        p[19].Should().Be(3f);
    }

    [Fact]
    public void LightParam_MapsViewSpaceToTheLightWithFullStrengthShadows()
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(3f, 1f, 5f), Vector3.Zero, Vector3.UnitY);
        var item = new GameLightInject.Item(new Vector3(1f, 2f, -1f), Vector3.One, 1f, 5f, 1f);
        var data = GameLightInject.Fill(in item, in view);
        var p = data.Values;

        // m_WorldViewInversMatrix (rows at float 52) takes a view-space point to world axes around the light.
        var world = new Vector3(2f, 0.5f, 4f);
        var viewPoint = new Vector4(Vector3.Transform(world, view), 1f);
        for (var row = 0; row < 3; row++)
        {
            var value = (p[52 + row * 4] * viewPoint.X) + (p[52 + row * 4 + 1] * viewPoint.Y) + (p[52 + row * 4 + 2] * viewPoint.Z) + p[52 + row * 4 + 3];
            var expected = row switch { 0 => world.X - item.Position.X, 1 => world.Y - item.Position.Y, _ => world.Z - item.Position.Z };
            value.Should().BeApproximately(expected, 1e-4f);
        }

        p[96].Should().Be(0f, "a static fade of zero keeps the shadow");
        p[97].Should().Be(0f, "a dynamic fade of zero keeps the shadow");
    }

    [Fact]
    public void LightParam_LeavesTheClipBoxOpen()
    {
        var item = new GameLightInject.Item(Vector3.Zero, Vector3.One, 1f, 5f, 1f);
        var data = GameLightInject.Fill(in item, Matrix4x4.Identity);
        var p = data.Values;
        for (var i = 0; i < 3; i++)
        {
            p[20 + i].Should().BeLessThan(-1e8f);
            p[24 + i].Should().BeGreaterThan(1e8f);
            p[52 + i * 4 + i].Should().Be(1f);
        }

        sizeof(LightParamData).Should().Be(400, "g_LightParam is 392 bytes, rounded to a constant buffer's 16");
    }

    [Fact]
    public void CameraParameter_StoresEachMatrixTransposed()
    {
        var view = Matrix4x4.CreateLookAt(new Vector3(1f, 2f, 3f), Vector3.Zero, Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(1f, 1f, 0.1f, 6f);
        var data = default(CameraParameterData);
        GameLightInject.FillCamera(data.Values, in view, in proj);
        var p = data.Values;

        // m_ViewMatrix row 0 is the view's first column; m_ViewProjectionMatrix at float 24, m_ProjectionMatrix at 72.
        p[0].Should().Be(view.M11);
        p[1].Should().Be(view.M21);
        p[3].Should().Be(view.M41);
        var viewProj = view * proj;
        p[24 + 3 * 4 + 2].Should().BeApproximately(viewProj.M34, 1e-6f);
        p[72 + 2 * 4 + 3].Should().BeApproximately(proj.M43, 1e-6f);
        sizeof(CameraParameterData).Should().Be(944);
    }

    [Fact]
    public void Light_CastsTheWorldTheCharactersAndObjectsByDefault()
    {
        var light = new SceneLight();
        light.CastShadows.Should().BeTrue();
        light.ShadowCasters.Should().Be(LightShadowCasters.All);
    }

    [Fact]
    public void Item_CastsOnlyForTheCastersItNames()
    {
        var world = new GameLightInject.Item(Vector3.Zero, Vector3.One, 1f, 5f, 1f, CastShadows: true, Casters: LightShadowCasters.World);
        world.Casts(LightShadowCasters.World).Should().BeTrue();
        world.Casts(LightShadowCasters.Characters).Should().BeFalse();
        world.Casts(LightShadowCasters.Objects).Should().BeFalse();
        (world with { CastShadows = false }).Casts(LightShadowCasters.World).Should().BeFalse();
    }

    [Fact]
    public void BoundsDistance_IsTheGapOutsideAndMinusTheNearestFaceInside()
    {
        GameLightInject.BoundsDistance(new Vector3(13f, 0f, 0f), Vector3.Zero, 5f).Should().BeApproximately(8f, 1e-5f);
        GameLightInject.BoundsDistance(new Vector3(8f, 9f, 0f), Vector3.Zero, 5f).Should().BeApproximately(5f, 1e-5f);
        GameLightInject.BoundsDistance(new Vector3(4f, 1f, 0f), Vector3.Zero, 5f).Should().BeApproximately(-1f, 1e-5f);
    }

    [Fact]
    public void GameRule_DropsTheShadowOfADimLight()
    {
        var lights = new List<GameLightInject.Item>
        {
            Lamp(0f, intensity: 0.5f, color: new Vector3(0.5f, 0.6f, 0.2f)),
            Lamp(0f, intensity: 0.5f, color: new Vector3(0.5f, 0.7f, 0.2f)),
        };
        GameLightInject.SelectLikeTheGame(lights, Vector3.Zero, 20);
        lights[0].CastShadows.Should().BeFalse("0.6 x 0.5 is not above 0.3");
        lights[1].CastShadows.Should().BeTrue();
    }

    [Fact]
    public void GameRule_KeepsTheNearestTwentyWithinTwoHundredMetres()
    {
        var lights = new List<GameLightInject.Item>();
        for (var i = 24; i >= 0; i--)
            lights.Add(Lamp(10f + i * 5f));
        lights.Add(Lamp(300f));

        GameLightInject.SelectLikeTheGame(lights, Vector3.Zero, 20);
        for (var i = 0; i < 25; i++)
            lights[i].CastShadows.Should().Be(24 - i < GameLightInject.GameShadowSlots, $"lamp at {10f + (24 - i) * 5f} m");
        lights[25].CastShadows.Should().BeFalse("past 200 m");
    }

    [Fact]
    public void GameRule_LetsCharactersCastForTheNearestAllowedLampsWithinSeventyFiveMetres()
    {
        var lights = new List<GameLightInject.Item>
        {
            Lamp(50f),
            Lamp(10f),
            Lamp(20f),
            Lamp(100f),
            Lamp(30f, LightShadowCasters.Characters),
            Lamp(5f, LightShadowCasters.World),
        };
        GameLightInject.SelectLikeTheGame(lights, Vector3.Zero, 2);

        lights[1].Casters.Should().Be(LightShadowCasters.All);
        lights[2].Casters.Should().Be(LightShadowCasters.All);
        lights[0].Casters.Should().Be(LightShadowCasters.World | LightShadowCasters.Objects, "two nearer lamps took the character shadows");
        lights[3].Casters.Should().Be(LightShadowCasters.World | LightShadowCasters.Objects, "past 75 m");
        lights[4].CastShadows.Should().BeFalse("a characters-only lamp past the allowance casts nothing");
        lights[5].Casters.Should().Be(LightShadowCasters.World);
        lights[5].CastShadows.Should().BeTrue();
    }

    [Fact]
    public void GameRule_KeepsCharactersFromCastingPastSeventyFiveMetres()
    {
        var lights = new List<GameLightInject.Item> { Lamp(74f), Lamp(76f) };
        GameLightInject.SelectLikeTheGame(lights, Vector3.Zero, 20);
        lights[0].Casters.Should().Be(LightShadowCasters.All);
        lights[1].Casters.Should().Be(LightShadowCasters.World | LightShadowCasters.Objects);
    }

    [Fact]
    public void GameRule_LeavesLightsWithoutAShadowAlone()
    {
        var lights = new List<GameLightInject.Item> { Lamp(1f) with { CastShadows = false } };
        GameLightInject.SelectLikeTheGame(lights, Vector3.Zero, 20);
        lights[0].CastShadows.Should().BeFalse();
        lights[0].Casters.Should().Be(LightShadowCasters.All);
    }

    [Fact]
    public void LightTemplate_TakesTheTargetOfALampsMaskDrawAsTheMaskWhateverItsSize()
    {
        GameDrawCapture.ClassifyTexture(DXGI_FORMAT.DXGI_FORMAT_R8_UNORM, screenSized: false, maskTarget: true, drawnThisFrame: true)
            .Should().Be(GameDrawCapture.LightInput.ShadowMask);
        GameDrawCapture.ClassifyTexture(DXGI_FORMAT.DXGI_FORMAT_R8_UNORM, screenSized: true, maskTarget: false, drawnThisFrame: true)
            .Should().Be(GameDrawCapture.LightInput.ShadowMask);
    }

    [Fact]
    public void LightTemplate_NeverKeepsATextureTheFrameDrewInto()
    {
        GameDrawCapture.ClassifyTexture(DXGI_FORMAT.DXGI_FORMAT_R8_UNORM, screenSized: false, maskTarget: false, drawnThisFrame: true)
            .Should().Be(GameDrawCapture.LightInput.None);
        GameDrawCapture.ClassifyTexture(DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT, screenSized: false, maskTarget: false, drawnThisFrame: true)
            .Should().Be(GameDrawCapture.LightInput.None);
        GameDrawCapture.ClassifyTexture(DXGI_FORMAT.DXGI_FORMAT_R8_UNORM, screenSized: false, maskTarget: false, drawnThisFrame: false)
            .Should().Be(GameDrawCapture.LightInput.Static);
        GameDrawCapture.ClassifyTexture(DXGI_FORMAT.DXGI_FORMAT_R32_TYPELESS, screenSized: false, maskTarget: false, drawnThisFrame: true)
            .Should().Be(GameDrawCapture.LightInput.OmniShadow);
        GameDrawCapture.ClassifyTexture(DXGI_FORMAT.DXGI_FORMAT_R24G8_TYPELESS, screenSized: true, maskTarget: false, drawnThisFrame: true)
            .Should().Be(GameDrawCapture.LightInput.Depth);
    }

    [Fact]
    public void FaceTest_KeepsASphereInOrTouchingTheFrustumAndDropsOneBesideIt()
    {
        var view = Matrix4x4.CreateLookAt(Vector3.Zero, -Vector3.UnitZ, Vector3.UnitY);
        var clip = view * Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2f, 1f, 0.05f, 10f);
        GameLightInject.SphereInFrustumSides(in clip, new Vector3(0f, 0f, -5f), 0.5f).Should().BeTrue();
        GameLightInject.SphereInFrustumSides(in clip, new Vector3(5.3f, 0f, -5f), 0.5f).Should().BeTrue("it overlaps the right side");
        GameLightInject.SphereInFrustumSides(in clip, new Vector3(7f, 0f, -5f), 0.5f).Should().BeFalse();
        GameLightInject.SphereInFrustumSides(in clip, new Vector3(0f, 0f, 5f), 0.5f).Should().BeFalse("behind the face");
    }

    // A lamp of range 1 whose bounds start the given distance away along x.
    private static GameLightInject.Item Lamp(float distance, LightShadowCasters casters = LightShadowCasters.All, float intensity = 1f, Vector3? color = null)
        => new(new Vector3(distance + 1f, 0f, 0f), color ?? Vector3.One, intensity, 1f, 1f, CastShadows: true, Casters: casters);
}
