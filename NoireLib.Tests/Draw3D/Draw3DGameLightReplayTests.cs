using FluentAssertions;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Core;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// Locks the pure parts of lighting Draw3D objects with the game's lights: which source takes a material, which game
/// shader a draw runs, and which meshes the game's ambient occlusion is computed with.
/// </summary>
public class Draw3DGameLightReplayTests
{
    [Fact]
    public void Lighting_ReplaysForDraw3DObjects_AndUsesTheGBufferForGameAssets()
    {
        var lighting = new Draw3DLighting();
        lighting.Source.Should().Be(LightingSource.GameReplay);
        lighting.GameAssetSource.Should().Be(LightingSource.GameGBuffer);
        Material.Lit(Vector4.One).LightingSource.Should().BeNull();
    }

    private static MaterialData Data(Material material)
    {
        MaterialData.TryFrom(material, out var data).Should().BeTrue();
        return data;
    }

    [Fact]
    public void Replay_TakesLitMaterials_AndUnlitOnesThatAsk()
    {
        var replay = Material.Lit(Vector4.One) with { LightingSource = LightingSource.GameReplay };
        ScenePass.WantsGameLight(Data(replay)).Should().BeTrue();
        ScenePass.WantsGameLight(Data(replay with { Blend = BlendMode.Premultiplied })).Should().BeTrue();
        ScenePass.WantsGameLight(Data(replay with { Domain = MaterialDomain.GroundDecal })).Should().BeFalse();
        ScenePass.WantsGameLight(Data(Material.Unlit(Vector4.One) with { LightingSource = LightingSource.GameReplay, Blend = BlendMode.Opaque })).Should().BeTrue();
        ScenePass.WantsGameLight(Data(Material.Lit(Vector4.One) with { LightingSource = LightingSource.Own })).Should().BeFalse();
    }

    [Fact]
    public void AoMerge_TakesOpaqueReplayedMeshes_NotTranslucentGlowingOrInjectedOnes()
    {
        var replay = Material.Lit(Vector4.One) with { LightingSource = LightingSource.GameReplay };
        ScenePass.WantsAoMerge(Data(replay)).Should().BeTrue();
        ScenePass.WantsAoMerge(Data(replay with { Blend = BlendMode.Premultiplied })).Should().BeFalse();
        ScenePass.WantsAoMerge(Data(replay with { Blend = BlendMode.Additive })).Should().BeFalse();
        ScenePass.WantsAoMerge(Data(replay with { LightingSource = LightingSource.GameGBuffer })).Should().BeFalse();
        ScenePass.WantsAoMerge(Data(replay with { LightingSource = LightingSource.Own })).Should().BeFalse();
    }

    [Fact]
    public void GBuffer_TakesOpaqueMeshesOnly_AndTheRestFallsBackToTheReplay()
    {
        var gbuffer = Material.Lit(Vector4.One) with { LightingSource = LightingSource.GameGBuffer };
        ScenePass.WantsGBuffer(Data(gbuffer)).Should().BeTrue();
        ScenePass.WantsGameLight(Data(gbuffer)).Should().BeTrue();

        var translucent = gbuffer with { Blend = BlendMode.Premultiplied };
        ScenePass.WantsGBuffer(Data(translucent)).Should().BeTrue();

        var glow = gbuffer with { Blend = BlendMode.Additive };
        ScenePass.WantsGBuffer(Data(glow)).Should().BeFalse();
        ScenePass.WantsGameLight(Data(glow)).Should().BeTrue();
    }

    [Fact]
    public void GBuffer_KeepsAHoveredMesh_AndItsCompanionDrawsTheHighlight()
    {
        var gbuffer = Material.Lit(Vector4.One) with { LightingSource = LightingSource.GameGBuffer };
        var data = Data(gbuffer);
        var hovered = new DrawItem { Mat = data, Color = SceneNode.DefaultHoverHighlight(Vector4.One), Injected = true };
        var resting = hovered with { Color = Vector4.One };

        ScenePass.WantsGBuffer(data).Should().BeTrue();
        ScenePass.NeedsCompanion(in hovered).Should().BeTrue();
        ScenePass.NeedsCompanion(in resting).Should().BeFalse();
        ScenePass.NeedsCompanion(resting with { Mat = Data(gbuffer with { OccludedAlpha = 0.4f }) }).Should().BeTrue();
    }

    [Fact]
    public void Identity_NamesPostEffectsByTheFileTheGameLoaded()
    {
        var loaded = new System.Collections.Generic.Dictionary<string, nint>(StringComparer.OrdinalIgnoreCase)
        {
            ["ToneMapping"] = 0x100,
            ["ToneAdjust"] = 0x200,
            ["Fog_GU"] = 0x300,
            ["ToneMapLut"] = 0x400,
        };

        var posts = GameShaderIdentity.BuildPosts(loaded);

        posts.Should().HaveCount(3);
        posts[0x100].Should().Be(GameDrawCapture.PostStage.ToneMap);
        posts[0x200].Should().Be(GameDrawCapture.PostStage.ToneAdjust);
        posts[0x300].Should().Be(GameDrawCapture.PostStage.Fog);
    }

    [Fact]
    public unsafe void ExclusionVolumes_ReachTheDecalShader_WithTheCharacterStencil()
    {
        var volumes = new[] { new ExcludeVolume(new Vector3(1f, 2f, 3f), 0.5f) };

        var data = ScenePass.ActorVolumes(volumes, 8u);

        data.ActorCount.Should().Be(1u);
        data.CharacterStencil.Should().Be(8u);
        data.Actors[0].Should().Be(1f);
        data.Actors[1].Should().Be(3f);
        data.Actors[2].Should().Be(0.5f);
        ScenePass.ActorVolumes(null, 0u).ActorCount.Should().Be(0u);
    }

    [Fact]
    public void Decals_FollowTheirSource_UnlessAdditive()
    {
        var decal = Material.Decal(DecalShape.Circle, Vector4.One) with { LightingSource = LightingSource.GameReplay };
        ScenePass.WantsDecalReplay(Data(decal)).Should().BeTrue();
        ScenePass.WantsDecalInjection(Data(decal)).Should().BeFalse();
        ScenePass.WantsDecalReplay(Data(decal with { Blend = BlendMode.Additive })).Should().BeFalse();
        ScenePass.WantsDecalReplay(Data(decal with { LightingSource = LightingSource.Own })).Should().BeFalse();

        var painted = decal with { LightingSource = LightingSource.GameGBuffer };
        ScenePass.WantsDecalInjection(Data(painted)).Should().BeTrue();
        ScenePass.WantsDecalReplay(Data(painted)).Should().BeTrue();
    }

    [Fact]
    public void Identity_NumbersVariantsInFileOrder()
    {
        var shaders = new[]
        {
            new GameRenderSources.GamePixelShader(0x10),
            default,
            new GameRenderSources.GamePixelShader(0x30),
        };

        var map = GameShaderIdentity.Build([new GameShaderIdentity.PackageShaders(GameShaderIdentity.PointLighting, shaders)]);

        map.Should().HaveCount(2);
        map[0x10].Should().Be(new GameShaderIdentity.Entry(GameShaderIdentity.PointLighting, 0));
        map[0x30].Should().Be(new GameShaderIdentity.Entry(GameShaderIdentity.PointLighting, 2));
    }

    [Fact]
    public void Capture_KeepsTheGamesCopies_OnlyFromItsGBufferOn()
    {
        using var capture = new GameDrawCapture(new GameShaderIdentity());

        capture.OnCopy(0x100, 0x200);
        capture.Records.Length.Should().Be(0);

        capture.OnGBufferBind(0, 0, 0);
        capture.OnCopy(0x100, 0x200);
        capture.OnCopy(0, 0x200);

        var records = capture.Records;
        records.Length.Should().Be(1);
        records[0].IsCopy.Should().BeTrue();
        records[0].CopyDestination.Should().Be(0x100);
        records[0].CopySource.Should().Be(0x200);
        records[0].Package.Should().Be(GameDrawCapture.CopyPackage);
    }
}
