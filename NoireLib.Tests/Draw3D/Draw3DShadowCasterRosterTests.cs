using FluentAssertions;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Assets;
using NoireLib.Draw3D.Core;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace NoireLib.Tests;

/// <summary>Verifies retained native caster collection independently of camera culling.</summary>
public class Draw3DShadowCasterRosterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Collect_LastReplayCasterOutsideCamera_QueuesCurrentWorldPose(bool cullAsGroup)
    {
        var scene = new Scene3D("casters");
        var group = scene.CreateNode();
        group.CullAsGroup = cullAsGroup;
        group.LocalPosition = new Vector3(8, 0, 0);
        var caster = group.CreateChild();
        caster.LocalPosition = new Vector3(2, 0, 0.5f);
        caster.SetMesh(MeshWithIndices(), ReplayMaterial());

        var overlay = scene.CreateNode();
        overlay.LocalPosition = new Vector3(0, 0, 0.5f);
        overlay.SetMesh(MeshWithIndices(), Material.Lit(Vector4.One) with { LightingSource = LightingSource.Own });

        var identity = Matrix4x4.Identity;
        var frame = new FrameContext(in identity, in identity, in identity, in identity, Vector3.Zero, 0,
            new Vector2(640, 480), Vector2.One, false, 0.1f, true, false, 1);
        using var pass = new ScenePass();
        using var stats = new RenderStats();
        pass.BeginCollect(in frame, mainPass: true);
        pass.AddScene(scene, stats, depthAvailable: true);
        stats.VisibleItems.Should().Be(1);
        pass.GameLitItemCount.Should().Be(0);
        pass.HadExplicitCasters.Should().BeFalse();
        pass.HadGBufferItems.Should().BeFalse();

        var candidates = new List<ShadowCasterRoster.Candidate>();
        Collect(candidates, scene).Should().Be(1);
        var queued = candidates.Should().ContainSingle().Which;
        queued.Node.Should().BeSameAs(caster);
        queued.World.Translation.Should().Be(new Vector3(10, 0, 0.5f));
    }

    [Fact]
    public void NoteCasterTrees_ShadowOnlySubtree_UsesOneFramePoseForItsCompanions()
    {
        const long present = 12;
        var scene = new Scene3D("shadow-only tree");
        var root = scene.CreateNode();
        var caster = root.CreateChild();
        caster.SetMesh(MeshWithIndices(), ReplayMaterial());
        var companion = root.CreateChild();
        companion.SetMesh(MeshWithIndices(), Material.Unlit(Vector4.One));
        companion.LocalPosition = new Vector3(1, 0, 0);
        var unrelated = scene.CreateNode();
        unrelated.SetMesh(MeshWithIndices(), Material.Unlit(Vector4.One));

        var candidates = new List<ShadowCasterRoster.Candidate>();
        Collect(candidates, scene);
        var queued = candidates.Should().ContainSingle().Which;
        queued.Node.NoteFramePose(queued.World, present);
        ShadowCasterRoster.NoteCasterTrees(candidates, [], present);

        companion.TryGetFramePose(present, out var pose).Should().BeTrue();
        pose.Translation.Should().Be(companion.LocalPosition);
        unrelated.HasFramePose(present).Should().BeFalse();
    }

    [Fact]
    public void Collect_ManualCasterQueuedForThisPresent_DoesNotQueueItTwice()
    {
        var scene = new Scene3D("manual");
        var node = scene.CreateNode();
        node.SetMesh(MeshWithIndices(), ReplayMaterial());
        node.ManualShadowPresent = 12;
        var candidates = new List<ShadowCasterRoster.Candidate>();

        ShadowCasterRoster.Collect([scene], LightingSource.GameReplay, LightingSource.GameGBuffer, candidates, pendingPresent: 12);
        candidates.Should().ContainSingle().Which.QueueNative.Should().BeFalse();

        ShadowCasterRoster.Collect([scene], LightingSource.GameReplay, LightingSource.GameGBuffer, candidates, pendingPresent: 13);
        candidates.Should().ContainSingle().Which.QueueNative.Should().BeTrue();
    }

    [Fact]
    public void Collect_HiddenAncestorOrScene_LeavesRetainedCasterUnqueued()
    {
        var scene = new Scene3D("hidden");
        var parent = scene.CreateNode();
        var caster = parent.CreateChild();
        caster.SetMesh(MeshWithIndices(), ReplayMaterial());
        var candidates = new List<ShadowCasterRoster.Candidate>();

        parent.Visible = false;
        Collect(candidates, scene);
        candidates.Should().BeEmpty();

        parent.Visible = true;
        scene.Visible = false;
        Collect(candidates, scene).Should().Be(0);
        candidates.Should().BeEmpty();

        scene.Visible = true;
        Collect(candidates, scene);
        candidates.Should().ContainSingle();
    }

    [Fact]
    public void Collect_ReparentedIntoSecondScene_OnlyNewSceneOwnsCandidate()
    {
        var oldScene = new Scene3D("old");
        var newScene = new Scene3D("new");
        var root = oldScene.CreateNode();
        var leaf = root.CreateChild();
        leaf.SetMesh(MeshWithIndices(), ReplayMaterial());

        var newParent = newScene.CreateNode();
        newParent.LocalPosition = new Vector3(7, 0, 0);
        root.SetParent(newParent);

        var candidates = new List<ShadowCasterRoster.Candidate>();
        Collect(candidates, oldScene).Should().Be(0);
        candidates.Should().BeEmpty();
        Collect(candidates, newScene, oldScene).Should().Be(1);
        var queued = candidates.Should().ContainSingle().Which;
        queued.Node.Should().BeSameAs(leaf);
        queued.World.Translation.Should().Be(newParent.LocalPosition);

        newParent.Visible = false;
        Collect(candidates, newScene);
        candidates.Should().BeEmpty();
    }

    [Fact]
    public void Collect_RemovedOrReplacedRenderer_DoesNotLeaveStaleCandidate()
    {
        var scene = new Scene3D("mutating");
        var node = scene.CreateNode();
        var old = node.SetMesh(MeshWithIndices(), ReplayMaterial());
        var candidates = new List<ShadowCasterRoster.Candidate>();

        node.SetMesh(MeshWithIndices(), ReplayMaterial() with { CastShadows = false });
        old.Material = ReplayMaterial() with { CastShadows = true };
        Collect(candidates, scene).Should().Be(0);
        candidates.Should().BeEmpty();

        node.Renderer!.Material = ReplayMaterial();
        Collect(candidates, scene);
        candidates.Should().ContainSingle();
        node.ClearMesh();
        Collect(candidates, scene).Should().Be(0);
        candidates.Should().BeEmpty();

        node.SetMesh(MeshWithIndices(), ReplayMaterial());
        scene.Remove(node).Should().BeTrue();
        Collect(candidates, scene).Should().Be(0);
        candidates.Should().BeEmpty();
    }

    [Fact]
    public void Collect_DisposedOrUnindexedMesh_IsNeverQueued()
    {
        var scene = new Scene3D("meshes");
        var node = scene.CreateNode();
        node.SetMesh(MeshWithIndices(indexCount: 0), ReplayMaterial());
        var candidates = new List<ShadowCasterRoster.Candidate>();
        Collect(candidates, scene);
        candidates.Should().BeEmpty();

        node.Renderer!.Mesh = MeshWithIndices(disposed: true);
        Collect(candidates, scene);
        candidates.Should().BeEmpty();

        node.Renderer.Mesh = MeshWithIndices();
        Collect(candidates, scene);
        candidates.Should().ContainSingle();
    }

    [Fact]
    public void Collect_LightingPoliciesKeepTheirExistingCastingSemantics()
    {
        var scene = new Scene3D("material policies");
        var inherited = scene.CreateNode();
        inherited.SetMesh(MeshWithIndices(), Material.Lit(Vector4.One));
        var gameAsset = scene.CreateNode();
        gameAsset.SetMesh(MeshWithIndices(), Material.Custom(GameMaterialPipeline.Name, Vector4.One, BlendMode.Opaque));
        var replay = scene.CreateNode();
        replay.SetMesh(MeshWithIndices(), ReplayMaterial());
        var gbuffer = scene.CreateNode();
        gbuffer.SetMesh(MeshWithIndices(), ReplayMaterial() with { LightingSource = LightingSource.GameGBuffer });
        var own = scene.CreateNode();
        own.SetMesh(MeshWithIndices(), ReplayMaterial() with { LightingSource = LightingSource.Own });
        var always = scene.CreateNode();
        always.SetMesh(MeshWithIndices(), Material.Unlit(Vector4.One) with { CastShadows = true, LightingSource = LightingSource.Own });
        var never = scene.CreateNode();
        never.SetMesh(MeshWithIndices(), ReplayMaterial() with { CastShadows = false });
        var decal = scene.CreateNode();
        decal.SetMesh(MeshWithIndices(), Material.Decal(DecalShape.Circle, Vector4.One) with { CastShadows = true });
        var blended = scene.CreateNode();
        blended.SetMesh(MeshWithIndices(), ReplayMaterial() with { Blend = BlendMode.Premultiplied });

        var candidates = new List<ShadowCasterRoster.Candidate>();
        ShadowCasterRoster.Collect([scene], LightingSource.Own, LightingSource.Own, candidates).Should().Be(3);
        candidates.Should().OnlyContain(x => x.Node == replay || x.Node == gbuffer || x.Node == always);
        ShadowCasterRoster.Collect([scene], LightingSource.GameReplay, LightingSource.Own, candidates).Should().Be(4);
        candidates.Should().Contain(x => x.Node == inherited).And.NotContain(x => x.Node == gameAsset);
        ShadowCasterRoster.Collect([scene], LightingSource.Own, LightingSource.GameGBuffer, candidates).Should().Be(4);
        candidates.Should().Contain(x => x.Node == gameAsset).And.NotContain(x => x.Node == inherited);

        gbuffer.Renderer!.Material = ReplayMaterial() with { CastShadows = false };
        ShadowCasterRoster.Collect([scene], LightingSource.Own, LightingSource.Own, candidates).Should().Be(2);
        candidates.Should().NotContain(x => x.Node == gbuffer);
    }

    private static int Collect(List<ShadowCasterRoster.Candidate> into, params Scene3D[] scenes)
        => ShadowCasterRoster.Collect(scenes, LightingSource.GameReplay, LightingSource.GameGBuffer, into);

    private static Material ReplayMaterial()
        => Material.Lit(Vector4.One) with { LightingSource = LightingSource.GameReplay };

    private static Mesh MeshWithIndices(int indexCount = 3, bool disposed = false)
    {
        // Queue selection uses mesh metadata without a game device.
        var mesh = (Mesh)RuntimeHelpers.GetUninitializedObject(typeof(Mesh));
        typeof(Mesh).GetField("<IndexCount>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mesh, indexCount);
        typeof(Mesh).GetField("disposed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mesh, disposed);
        typeof(Mesh).GetField("<LocalBounds>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mesh, new BoundingSphere(Vector3.Zero, 0.1f));
        typeof(Mesh).GetField("<LocalMin>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mesh, new Vector3(-0.1f));
        typeof(Mesh).GetField("<LocalMax>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(mesh, new Vector3(0.1f));
        return mesh;
    }
}
