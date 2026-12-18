using NoireLib.Draw3D.Assets;
using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using NoireLib.Helpers;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;

namespace NoireLib.Draw3D.Core;

// Consecutive sorted items sharing a mesh, a material and a depth role. Drawn in one instanced call when
// Instanced, else one by one.
internal struct DrawRun
{
    public int Start;          // into the sorted order
    public int Count;
    public bool Instanced;
    public int InstanceStart;  // into the frame's instance upload
}

internal struct DrawItem
{
    public Mesh? Mesh;
    public OcclusionFilter? Occluders;
    public int MatHash;
    public int DynStartIndex;
    public int DynIndexCount;
    public MaterialData Mat;
    public Vector4 Color;
    public Matrix4x4 World;
    public bool WritesPrivateDepth;
    public Vector3 BoundsCenter;
    public float BoundsRadius;
    public float EyeDistance;
    public IReadOnlyList<ExcludeVolume>? ExcludeVolumes;
    public Vector4 OutlineColor; // w > 0 = outlined
    public float OutlineWidth;   // screen pixels
    public bool GameLit;         // lit by the game's own lights when this frame's replay succeeds
    public bool Injected;        // in the game's G-buffer this frame: only what the game cannot draw is drawn here
}

[StructLayout(LayoutKind.Sequential)]
internal struct FrameCBData
{
    public Matrix4x4 ViewProj;
    public Matrix4x4 InvViewProj;
    public Vector4 EyePosTime;
    public Vector4 Viewport;
    public Vector4 DepthUv;
    public Vector4 DepthCal;
    public Vector4 Ambient;
    public Vector4 LightDirIntensity;
    public Vector4 LightColor;
    public Vector4 WorldHeightRegion; // xy = region min XZ, z = 1/regionSize, w = 1 when the height map is valid
    public Vector4 DepthJitter;       // xy = display-uv offset of this pixel's world ray in the game's jittered depth
}

[StructLayout(LayoutKind.Sequential)]
internal struct ObjectCBData
{
    public Matrix4x4 World;
    public Matrix4x4 InvWorld;
    public Vector4 BaseColor;
    public Vector4 Params0;
    public Vector4 Params1;
    public Vector4 Params2; // x = decal projection (0 = all surfaces, 1 = highest only), y = box top world Y,
                            // z = outline reference footprint scale (0 = constant-thickness rim)
    public Vector4 OutlineColor; // straight alpha, alpha 0 falls back to BaseColor
    public Vector4 Params3;      // G-buffer injection puts dye colour in rgb and strength in w
}

// Matches OccluderCB in Common.hlsli.
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct OccluderCBData
{
    public const uint WorldHides = 1;
    public const uint CharactersHide = 2;
    public const uint ListedHide = 4;

    public uint Mode;
    public uint Count;
    public uint CharacterStencil;
    public uint Pad;
    public fixed float A[OcclusionFilter.MaxVolumes * 4];
    public fixed float B[OcclusionFilter.MaxVolumes * 4];
}

// Matches ActorCB in Common.hlsli. Each actor packs as (worldX, worldZ, radius, unused).
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ActorCBData
{
    public uint ActorCount;
    public uint CharacterStencil; // 0 = feature off
    public uint Pad1, Pad2;
    public fixed float Actors[ScenePass.MaxActorVolumes * 4];
}

internal sealed unsafe class ScenePass : IDisposable
{
    private const int MaxDynamicVertices = 65535;

    // Matches MAX_DECAL_ACTORS in Common.hlsli.
    internal const int MaxActorVolumes = 64;

    private GpuBuffer? frameCb;
    private GpuBuffer? objectCb;
    private GpuBuffer? actorCb;
    private GpuBuffer? occluderCb;
    private readonly DynamicRing instanceRing = new(D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER, 4096 * 80, "instance");
    private readonly DynamicRing dynVertexRing = new(D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER, 16384 * 48, "dynamic-vertex");
    private readonly DynamicRing dynIndexRing = new(D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER, 49152 * 2, "dynamic-index");

    private DrawItem[] items = new DrawItem[256];
    private ulong[] keys = new ulong[256];

    // Sorting moves the keys and these indices, never the items.
    private int[] order = new int[256];
    private DrawRun[] runs = new DrawRun[256];
    private int runCount;
    private uint instanceBase;
    private int itemCount;
    private int sequence;
    private uint currentCharacterStencil;
    private FrustumPlanes frustum;
    private Matrix4x4 collectViewProj;
    private Vector3 eyePos;
    private bool collectingForMainPass;
    private long collectFrameId;
    private FrameCBData lastFrameData; // what Execute left in the frame constant buffer
    private OcclusionCuller? occlusion; // null when groups are not tested against the game world this pass
    private Mesh? probeCube;

    // Main pass only. A render-to-texture view has no usable vertical focal length and draws full detail.
    private Draw3DPerformance.Snapshot perfSnapshot;
    private bool perfApplicable;
    private float projFocalY;   // NDC vertical units per view-space unit at unit depth
    private float halfViewportH;
    private bool hasOutlined;
    private float maxOutlineWidth;
    private bool lastPrivateDepthWritten;
    private int gameLitCount;
    private int gameLitDecalCount;
    private bool explicitCasters;
    private bool gameLitDecals;
    private bool gbufferItems;

    // Where this frame's dynamic geometry landed in the rings, for passes that replay it.
    private bool lastHasDynamic;
    private uint lastDynVbOffset;
    private uint lastDynIbOffset;

    public bool HasOutlinedItems => hasOutlined;

    // Items of the current main pass that ask for the game's lights.
    public int GameLitItemCount => gameLitCount;

    // Decals of the current main pass lit by replaying the game's lighting.
    public int GameLitDecalCount => gameLitDecalCount;

    // Whether the last main pass drew a material that asks to cast shadows outright.
    public bool HadExplicitCasters => explicitCasters;

    // Whether the last main pass met a decal asking for the game's lights.
    public bool HadGameLitDecals => gameLitDecals;

    // Set when this frame's game-lit decals are already in the game's G-buffer: the pass leaves them out.
    public bool GameLitDecalsInjected { get; set; }

    // Whether the last main pass met a mesh asking for the game's G-buffer.
    public bool HadGBufferItems => gbufferItems;

    // The present a node must have been queued at for the G-buffer to stand in for its draw this frame. -1 = none ran.
    public long GBufferInjectedPresent { get; set; } = -1;

    // The present whose queue the frame being drawn holds. A mesh queued then (a shadow caster, the G-buffer, the
    // occlusion) draws at the pose it was queued with: anything moved after the queue, a gizmo drag included, would
    // otherwise show its outline, its replayed light and its own shadow a frame apart.
    public long FramePosePresent { get; set; } = -1;

    // The last main pass met a node carrying a light, culled or not.
    public bool HadLights => lightsSeen;

    private bool lightsSeen;

    // Set while the G-buffer injection runs: a mesh it did not draw this frame, newly spawned, is left out of the
    // frame rather than drawn another way.
    public bool HoldUninjected { get; set; }

    // Whether an item of the last main pass resolved to see-through, snapshot or not.
    public bool LastWantedOpaqueDepth { get; private set; }

    // Whether an item of the last main pass occluded against the snapshot.
    public bool LastUsedOpaqueDepth { get; private set; }

    // The scene depth as the water pass ended (t7), or 0. On a water texel, what the game drew nearer than this
    // after the water occludes with the full depth; the rest reads the opaque copy.
    public nint WaterSurfaceDepthSrv { get; set; }

    // What the item occludes against: t0 everywhere, t6 on the texels the stencil marks as water. SeeThrough reads
    // the snapshot on both, Occlude the full depth on both, SeeThroughWater the full depth with the snapshot on water.
    // Without a snapshot the full depth stands in and the item asks for one.
    internal static nint OcclusionSrv(in MaterialData mat, TranslucentOcclusion fallback, nint sceneDepthSrv, nint opaqueDepthSrv, ref bool wanted, ref bool used, out nint waterSrv)
        => OcclusionSrv(in mat, fallback, sceneDepthSrv, opaqueDepthSrv, 0, ref wanted, ref used, out waterSrv, out _);

    // surfaceSrv is the water-surface depth (t7), bound only where the full depth is read with the copy on water.
    internal static nint OcclusionSrv(in MaterialData mat, TranslucentOcclusion fallback, nint sceneDepthSrv, nint opaqueDepthSrv, nint waterSurfaceSrv, ref bool wanted, ref bool used, out nint waterSrv, out nint surfaceSrv)
    {
        var mode = mat.Translucent ?? fallback;
        waterSrv = sceneDepthSrv;
        surfaceSrv = 0;
        if (mode == TranslucentOcclusion.Occlude)
            return sceneDepthSrv;

        wanted = true;
        if (opaqueDepthSrv == 0 || sceneDepthSrv == 0)
            return sceneDepthSrv;

        used = true;
        waterSrv = opaqueDepthSrv;
        if (mode == TranslucentOcclusion.SeeThrough)
            return opaqueDepthSrv;

        surfaceSrv = waterSurfaceSrv;
        return sceneDepthSrv;
    }

    public int CountTopSurfaceDecals()
    {
        var n = 0;
        for (var i = 0; i < itemCount; i++)
            if (IsTopSurfaceDecal(in items[i]))
                n++;
        return n;
    }

    // NegativeInfinity when there are no HighestOnly decals.
    public float MaxTopSurfaceDecalBoxTopY()
    {
        var top = float.NegativeInfinity;
        for (var i = 0; i < itemCount; i++)
        {
            ref var item = ref items[i];
            if (IsTopSurfaceDecal(in item))
                top = MathF.Max(top, BoxTopY(in item.World));
        }
        return top;
    }

    private static bool IsTopSurfaceDecal(in DrawItem item)
        => item.Mat.Domain == MaterialDomain.GroundDecal && item.Mat.ProjectionMode > 0.5f;

    private static float BoxTopY(in Matrix4x4 world)
        => world.M42 + 0.5f * (MathF.Abs(world.M12) + MathF.Abs(world.M22) + MathF.Abs(world.M32));

    public bool LastPrivateDepthWritten => lastPrivateDepthWritten;

    public float MaxOutlineWidthPixels => maxOutlineWidth;

    public readonly List<Vertex3D> DynVertices = new(4096);

    public readonly List<ushort> DynIndices = new(8192);

    public readonly List<GpuTexture> KeyedTextures = new();

    private InstanceData[] instanceScratch = new InstanceData[256];

    // Instanced draws only change the material params. Any non-instanced write invalidates the cache.
    private bool objectCbCacheValid;
    private Vector4 objectCbParams0;
    private Vector4 objectCbParams1;
    private Vector4 objectCbParams2;
    private Vector4 objectCbParams3;
    private Vector4 objectCbOccludedFade;

    public int DynamicVertexBudget => MaxDynamicVertices - DynVertices.Count;

    public void BeginCollect(in FrameContext frame, bool mainPass, OcclusionCuller? occlusionCuller = null)
    {
        occlusion = occlusionCuller;
        itemCount = 0;
        sequence = 0;
        frustum = FrustumPlanes.FromViewProj(frame.ViewProj);
        collectViewProj = frame.ViewProj;
        eyePos = frame.EyePos;
        collectingForMainPass = mainPass;
        collectFrameId = frame.FrameId;
        hasOutlined = false;
        maxOutlineWidth = 0f;
        gameLitCount = 0;
        gameLitDecalCount = 0;

        perfSnapshot = NoireDraw3D.Performance.Take();
        projFocalY = frame.Proj.M22;
        halfViewportH = frame.ViewportSize.Y * 0.5f;
        perfApplicable = mainPass && !frame.UsedFallbackCamera && projFocalY is > 0.1f and < 20f;
        if (mainPass)
        {
            explicitCasters = false;
            gameLitDecals = false;
            gbufferItems = false;
            lightsSeen = false;
            DynVertices.Clear();
            DynIndices.Clear();
            KeyedTextures.Clear();
        }
    }

    public void AddScene(Scene3D scene, RenderStats stats, bool depthAvailable)
    {
        if (!scene.Visible)
            return;

        lock (Scene3D.GraphLock)
        {
            foreach (var root in scene.Roots)
                CollectNode(root, stats, depthAvailable);
        }
    }

    private void CollectNode(SceneNode node, RenderStats stats, bool depthAvailable)
    {
        if (!node.Visible || node.Destroyed)
            return;

        if (collectingForMainPass && node.Light != null)
            lightsSeen = true;

        // Already drawn by the G-buffer injection this frame. Its children were not submitted and still draw.
        if (collectingForMainPass && node.GameLitFrameId == collectFrameId)
        {
            foreach (var skipped in node.Children)
                CollectNode(skipped, stats, depthAvailable);

            return;
        }

        if (node.CullAsGroup && node.TryGetGroupBounds(out var groupSphere, out var groupBox))
        {
            if (!frustum.Intersects(groupSphere))
            {
                stats.CulledItems++;
                return;
            }

            if (occlusion != null && !node.GroupShowsThroughWorld && !occlusion.Test(node, in groupBox, eyePos, perfSnapshot.OcclusionMarginMeters, perfSnapshot.OcclusionMarginRadians))
            {
                stats.CulledItems++;
                stats.OccludedGroups++;
                return;
            }
        }

        var renderer = node.Renderer;
        if (renderer != null)
        {
            var mesh = renderer.Mesh;
            var material = renderer.Material;
            if (mesh.IsDisposed)
            {
                stats.DisposedAssetDraws++;
            }
            else if (!renderer.TryGetDrawData(out var mat, out var matHash))
            {
                stats.DisposedAssetDraws++;
            }
            else
            {
                if (collectingForMainPass && material.CastShadows == true)
                    explicitCasters = true;

                // In the game's G-buffer this frame: the game draws and lights it, this pass draws the rest.
                var injected = false;
                if (collectingForMainPass && WantsGBuffer(in mat))
                {
                    gbufferItems = true;
                    injected = node.GBufferPresent >= 0 && node.GBufferPresent == GBufferInjectedPresent;
                    if (!injected && HoldUninjected)
                    {
                        foreach (var child in node.Children)
                            CollectNode(child, stats, depthAvailable);
                        return;
                    }
                }

                if (collectingForMainPass && WantsDecalInjection(in mat))
                {
                    gameLitDecals = true;
                    if (GameLitDecalsInjected)
                    {
                        foreach (var child in node.Children)
                            CollectNode(child, stats, depthAvailable);
                        return;
                    }
                }

                var world = node.TryGetFramePose(FramePosePresent, out var framePose) ? framePose : node.ResolveDrawWorld();
                AddMeshItem(mesh, mat, material.Texture, world, renderer.Tint * material.Color, node.Layer, renderer.CastsIntoPrivateDepth, stats, depthAvailable, renderer.ExcludeVolumes, renderer.OutlineColor, renderer.OutlineWidthPixels, matHash, renderer.Occlusion, injected);
            }
        }

        foreach (var child in node.Children)
            CollectNode(child, stats, depthAvailable);
    }

    public void AddMeshItem(Mesh mesh, in MaterialData mat, GpuTexture? texture, in Matrix4x4 world, Vector4 color, int layer, bool castsDepth, RenderStats stats, bool depthAvailable, IReadOnlyList<ExcludeVolume>? excludeVolumes = null, Vector4 outlineColor = default, float outlineWidth = 0f, int matHash = 0, OcclusionFilter? occluders = null, bool injected = false)
    {
        TouchFilter(occluders);

        if ((!depthAvailable && ShouldHideWithoutDepth(mat)) || (color.W <= 0f && outlineColor.W <= 0f && mat.DecalOutlineColor.W <= 0f))
        {
            stats.CulledItems++;
            return;
        }

        var bounds = mesh.LocalBounds.Transform(world);
        if (!frustum.Intersects(bounds))
        {
            stats.CulledItems++;
            return;
        }

        var distance = Vector3.Distance(bounds.Center, eyePos);

        // Wholly past the end of its fade. The shader fades by view depth, which clip w is.
        if (mat.Occlusion.W > mat.Occlusion.Z
            && Vector4.Transform(new Vector4(bounds.Center, 1f), collectViewProj).W - bounds.Radius >= mat.Occlusion.W)
        {
            stats.CulledItems++;
            return;
        }

        var drawMesh = mesh;
        if (perfApplicable)
        {
            if (perfSnapshot.MaxDrawDistance > 0f && distance > perfSnapshot.MaxDrawDistance)
            {
                stats.CulledItems++;
                return;
            }

            var screenRadius = distance > 1e-3f ? bounds.Radius * projFocalY * halfViewportH / distance : float.MaxValue;

            if (perfSnapshot.MinScreenPixels > 0f && outlineColor.W <= 0f && screenRadius < perfSnapshot.MinScreenPixels)
            {
                stats.CulledItems++;
                return;
            }

            if (mesh.LodCount > 0 && mat.Domain != MaterialDomain.GroundDecal)
                drawMesh = mesh.SelectLod(Draw3DPerformance.SelectLevel(screenRadius, mesh.LodCount, in perfSnapshot));
        }

        if (texture != null && texture.HasKeyedMutex && collectingForMainPass && !KeyedTextures.Contains(texture))
            KeyedTextures.Add(texture);

        if (outlineColor.W > 0f && mat.Domain != MaterialDomain.GroundDecal)
        {
            hasOutlined = true;
            maxOutlineWidth = MathF.Max(maxOutlineWidth, outlineWidth);
        }

        var decal = mat.Domain == MaterialDomain.GroundDecal;
        // An injected mesh goes through the replay only for the part the world hides, which the game never lights.
        var gameLit = collectingForMainPass
                      && (injected ? mat.Occlusion.X > 0f && WantsGameLight(in mat) : decal ? WantsDecalReplay(in mat) : WantsGameLight(in mat));
        if (gameLit && decal)
            gameLitDecalCount++;
        else if (gameLit)
            gameLitCount++;

        Append(new DrawItem
        {
            Mesh = drawMesh,
            Occluders = occluders,
            MatHash = matHash,
            Mat = mat,
            Color = color,
            World = world,
            WritesPrivateDepth = mat.Bucket == 0 && castsDepth && !injected,
            BoundsCenter = bounds.Center,
            BoundsRadius = bounds.Radius,
            EyeDistance = distance,
            ExcludeVolumes = excludeVolumes,
            OutlineColor = outlineColor,
            OutlineWidth = outlineWidth,
            GameLit = gameLit,
            Injected = injected,
        }, layer, distance);
        stats.VisibleItems++;
    }

    internal static LightingSource ResolveLighting(in MaterialData mat)
        => mat.Lighting ?? (mat.CustomPipeline == GameMaterialPipeline.Name ? NoireDraw3D.Lighting.GameAssetSource : NoireDraw3D.Lighting.Source);

    // Materials with a G-buffer encoding. Unlit ones only when they ask themselves.
    internal static bool HasGameEncoding(in MaterialData mat) => HasGameEncoding(mat.Domain, mat.Lighting, mat.CustomPipeline);

    internal static bool HasGameEncoding(MaterialDomain domain, LightingSource? lighting, string? pipeline)
        => pipeline == null
            ? domain == MaterialDomain.Lit || (domain == MaterialDomain.Unlit && lighting.HasValue)
            : pipeline is GltfPbrPipeline.Name or GameMaterialPipeline.Name;

    // Decals painted into the game's own albedo, lit by the game with the surface under them. An additive decal stays a glow.
    internal static bool WantsDecalInjection(in MaterialData mat)
        => mat.Domain == MaterialDomain.GroundDecal
           && mat.Blend != BlendMode.Additive
           && ResolveLighting(in mat) == LightingSource.GameGBuffer;

    // Decals lit by replaying the game's lighting over its surface: GameReplay, and GameGBuffer when not painted in.
    internal static bool WantsDecalReplay(in MaterialData mat)
        => mat.Domain == MaterialDomain.GroundDecal
           && mat.Blend != BlendMode.Additive
           && ResolveLighting(in mat) != LightingSource.Own;

    // A mesh the game drew in its G-buffer still needs this pass for a colour above 1 (a hover highlight) or the part
    // the world hides at the material's hidden opacity.
    internal static bool NeedsCompanion(in DrawItem item)
        => item.Color.X > 1f || item.Color.Y > 1f || item.Color.Z > 1f || item.Mat.Occlusion.X > 0f;

    // Meshes the game draws into its own G-buffer: opaque ones, and translucent ones as a faded pattern. A glow and a
    // glTF material's PBR maps only survive the replay.
    internal static bool WantsGBuffer(in MaterialData mat)
        => (mat.Bucket == 0 || (mat.Bucket == 2 && mat.Blend == BlendMode.Premultiplied))
           && ResolveLighting(in mat) == LightingSource.GameGBuffer && HasGameEncoding(in mat)
           && mat.CustomPipeline != GltfPbrPipeline.Name;

    // Opaque meshes lit by the replay: the game's ambient occlusion is computed with their depth and normals
    // (GameAoMerge). Translucent and additive ones stay out, as the game's own translucent surfaces do.
    internal static bool WantsAoMerge(in MaterialData mat)
        => mat.Bucket == 0 && mat.Blend != BlendMode.Additive && WantsGameLight(in mat) && !WantsGBuffer(in mat);

    // Lit by replaying the game's lighting: GameReplay, and GameGBuffer where the G-buffer cannot take the material
    // or did not run this frame.
    internal static bool WantsGameLight(in MaterialData mat)
        => mat.Bucket != 1 && ResolveLighting(in mat) != LightingSource.Own && HasGameEncoding(in mat);

    // Hands the game-lit decals of this main pass to the replay's decal layer.
    public void CollectGameLitDecals(RouteAReplay replay)
    {
        if (gameLitDecalCount == 0)
            return;

        for (var i = 0; i < itemCount; i++)
        {
            ref var item = ref items[i];
            if (item.GameLit && item.Mesh != null && item.Mat.Bucket == 1)
                replay.AddDecal(new RouteAReplay.DecalItem(item.Mesh, item.World, item.Color, item.Mat, item.ExcludeVolumes));
        }
    }

    // Hands the game-lit items of this main pass to the replay, which draws them into its G-buffer. Opaque and
    // translucent items light separately. Immediate-mode geometry needs UploadDynamic first. Returns how many were
    // handed over.
    public int CollectGameLit(RouteAReplay replay, bool translucent)
    {
        if (gameLitCount == 0)
            return 0;

        var count = 0;
        for (var i = 0; i < itemCount; i++)
        {
            ref var item = ref items[i];
            if (!item.GameLit || item.Mat.Bucket == 1 || (item.Mat.Bucket == 2) != translucent)
                continue;

            if (item.Mesh == null && !lastHasDynamic)
                continue;

            count++;

            var kind = item.Mat.CustomPipeline switch
            {
                GltfPbrPipeline.Name => RouteAReplay.Kind.Gltf,
                GameMaterialPipeline.Name => RouteAReplay.Kind.GameAsset,
                _ => RouteAReplay.Kind.Lit,
            };

            // Game materials: Params0 = dye, Params2 = normal strength, specular strength, dye reference.
            var geometry = item.Mesh != null
                ? RouteAReplay.Geometry.Of(item.Mesh)
                : new RouteAReplay.Geometry((nint)dynVertexRing.Buffer, lastDynVbOffset, (nint)dynIndexRing.Buffer, lastDynIbOffset, DXGI_FORMAT.DXGI_FORMAT_R16_UINT, (uint)item.DynIndexCount, (uint)item.DynStartIndex);
            replay.Add(new RouteAReplay.Item(
                geometry,
                item.World,
                item.Color,
                item.Mat.Textured ? item.Mat.TexSrv : 0,
                item.Mat.AuxSrv0,
                item.Mat.AuxSrv1,
                kind,
                kind == RouteAReplay.Kind.Lit ? Vector4.Zero : item.Mat.Params0,
                item.Mat.SurfaceParams,
                item.Mat.Cull));
        }

        return count;
    }

    // The range must already be appended to DynVertices and DynIndices.
    // Keeps a filter's listed objects refreshed for as long as something draws with it.
    private void TouchFilter(OcclusionFilter? filter)
    {
        if (filter == null)
            return;

        if (collectFrameId - filter.LastDrawnFrame > 120)
            Scene.OcclusionFilterService.Register(filter);
        filter.LastDrawnFrame = collectFrameId;
    }

    public void AddDynamicItem(int startIndex, int indexCount, in MaterialData mat, Vector4 color, in Matrix4x4 world, int layer, Vector3 center, float radius, RenderStats stats, bool depthAvailable, OcclusionFilter? occluders = null)
    {
        TouchFilter(occluders);

        if (indexCount == 0)
            return;

        if ((!depthAvailable && ShouldHideWithoutDepth(mat)) || color.W <= 0f)
        {
            stats.CulledItems++;
            return;
        }

        var distance = Vector3.Distance(center, eyePos);
        Append(new DrawItem
        {
            Mesh = null,
            Occluders = occluders,
            DynStartIndex = startIndex,
            DynIndexCount = indexCount,
            Mat = mat,
            Color = color,
            World = world,
            BoundsCenter = center,
            BoundsRadius = radius,
            EyeDistance = distance,
        }, layer, distance);
        stats.VisibleItems++;
    }

    // Rects are UVs as (minX, minY, maxX, maxY).
    public void ComputeRectOcclusion(in FrameContext frame, Vector4[] rects, float[] plateDistances, float[] factors, int count, float behindFactor, float[]? coveringItemFar = null)
    {
        // Only the wholesale-VP camera reaches the fallback. Its Proj is identity.
        var gy = frame.Proj.M22 is > 0.1f and < 20f ? frame.Proj.M22 : 1.4f;
        var gx = frame.Proj.M11 is > 0.05f and < 20f ? frame.Proj.M11 : gy * (frame.ViewportSize.Y / MathF.Max(frame.ViewportSize.X, 1f));

        for (var r = 0; r < count; r++)
        {
            factors[r] = 1f;
            if (coveringItemFar != null)
                coveringItemFar[r] = 0f;
        }

        for (var i = 0; i < itemCount; i++)
        {
            ref var item = ref items[i];
            var clip = Vector4.Transform(new Vector4(item.BoundsCenter, 1f), frame.ViewProj);
            if (clip.W <= 0.05f)
                continue;

            var uvX = clip.X / clip.W * 0.5f + 0.5f;
            var uvY = 0.5f - clip.Y / clip.W * 0.5f;
            var radiusU = item.BoundsRadius * gx / clip.W * 0.5f * 1.25f; // 1.25 = conservative slack
            var radiusV = item.BoundsRadius * gy / clip.W * 0.5f * 1.25f;

            for (var r = 0; r < count; r++)
            {
                if (factors[r] != 1f)
                    continue;

                var rect = rects[r];
                var overlaps = uvX + radiusU >= rect.X && uvX - radiusU <= rect.Z
                            && uvY + radiusV >= rect.Y && uvY - radiusV <= rect.W;
                if (!overlaps)
                    continue;

                if (plateDistances[r] >= item.EyeDistance + item.BoundsRadius)
                {
                    factors[r] = behindFactor;
                    if (coveringItemFar != null)
                        coveringItemFar[r] = item.EyeDistance + item.BoundsRadius;
                }
            }
        }
    }

    private static bool ShouldHideWithoutDepth(in MaterialData mat)
        => mat.Domain == MaterialDomain.GroundDecal
           || (mat.Depth == DepthMode.TestOnly && mat.WhenDepthUnavailable == DepthUnavailableBehavior.Hide);

    private void Append(in DrawItem item, int layer, float distance)
    {
        if (itemCount == items.Length)
        {
            Array.Resize(ref items, items.Length * 2);
            Array.Resize(ref keys, keys.Length * 2);
        }

        var bucket = item.Mat.Bucket;
        var depthQ = SortKey.QuantizeDistance(distance);
        var pipelineId = (byte)(((int)item.Mat.Domain << 2) | (item.Mat.Textured ? 1 : 0) | (item.Mat.CustomPipeline != null ? 2 : 0) | (item.GameLit ? 0x40 : 0));
        // The mesh takes part so draws sharing a mesh and a material sort next to each other and batch.
        var meshHash = item.Mesh != null ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(item.Mesh) * 397 : 0;
        var matHash = item.MatHash != 0 ? item.MatHash : item.Mat.GetHashCode();
        var materialId = (ushort)((matHash ^ meshHash) & 0xFFFF);

        // Opaque: state-grouped. Decal: layer then creation order. Transparent: back-to-front unless opted into batching.
        ulong key = bucket switch
        {
            0 => SortKey.MakeGrouped(0, layer, pipelineId, materialId, depthQ, sequence),
            1 => SortKey.Make(1, layer, 0, 0, 0, sequence, backToFront: false),
            _ => item.Mat.UnorderedBatching
                ? SortKey.MakeGrouped(2, layer, pipelineId, materialId, (ushort)~depthQ, sequence)
                : SortKey.Make(2, layer, depthQ, pipelineId, materialId, sequence, backToFront: true),
        };

        keys[itemCount] = key;
        items[itemCount] = item;
        itemCount++;
        sequence++;
    }

    // The frame's immediate-mode geometry, written once per main pass: before the replay draws it, or by Execute.
    public void UploadDynamic(RenderDevice device, ID3D11DeviceContext* ctx)
    {
        if (dynamicUploadedFor == collectFrameId && collectingForMainPass)
            return;

        uint dynVbOffset = 0, dynIbOffset = 0;
        var hasDynamic = collectingForMainPass && DynVertices.Count > 0 && DynIndices.Count > 0;
        if (hasDynamic)
        {
            dynVertexRing.BeginFrame();
            dynIndexRing.BeginFrame();
            var vSpan = CollectionsMarshal.AsSpan(DynVertices);
            var iSpan = CollectionsMarshal.AsSpan(DynIndices);
            fixed (Vertex3D* v = vSpan)
            {
                if (!dynVertexRing.TryWrite(device, ctx, v, (uint)(vSpan.Length * sizeof(Vertex3D)), (uint)sizeof(Vertex3D), out dynVbOffset))
                    hasDynamic = false;
            }

            fixed (ushort* i = iSpan)
            {
                if (hasDynamic && !dynIndexRing.TryWrite(device, ctx, i, (uint)(iSpan.Length * sizeof(ushort)), 2, out dynIbOffset))
                    hasDynamic = false;
            }
        }

        lastHasDynamic = hasDynamic;
        lastDynVbOffset = dynVbOffset;
        lastDynIbOffset = dynIbOffset;
        dynamicUploadedFor = collectingForMainPass ? collectFrameId : -1;
    }

    private long dynamicUploadedFor = -1;

    // Groups the sorted items into runs and uploads every instance of the frame in one write.
    private void BuildRuns(RenderDevice device, ID3D11DeviceContext* ctx, ShaderLibrary shaders)
    {
        runCount = 0;
        slotCount = 0;
        var instanceTotal = 0;

        var i0 = 0;
        while (i0 < itemCount)
        {
            ref var item = ref items[order[i0]];
            var batchable = item.Mesh != null && !item.Injected && item.Mat.Domain != MaterialDomain.GroundDecal
                            && (item.Mat.CustomPipeline == null || shaders.SupportsInstancing(item.Mat.CustomPipeline));
            var run = 1;
            if (batchable)
            {
                while (i0 + run < itemCount)
                {
                    ref var next = ref items[order[i0 + run]];
                    if (!ReferenceEquals(next.Mesh, item.Mesh) || next.WritesPrivateDepth != item.WritesPrivateDepth || next.GameLit != item.GameLit
                        || !ReferenceEquals(next.Occluders, item.Occluders)
                        || next.MatHash != item.MatHash || !next.Mat.Equals(item.Mat))
                        break;

                    run++;
                }
            }

            var instanced = run > 1 || (batchable && perfSnapshot.BatchedObjectConstants);
            if (runCount == runs.Length)
                Array.Resize(ref runs, runs.Length * 2);
            runs[runCount++] = new DrawRun { Start = i0, Count = run, Instanced = instanced, InstanceStart = instanced ? instanceTotal : -1 };

            if (instanced)
            {
                if (instanceScratch.Length < instanceTotal + run)
                    Array.Resize(ref instanceScratch, Math.Max(instanceTotal + run, instanceScratch.Length * 2));
                for (var k = 0; k < run; k++)
                {
                    ref var member = ref items[order[i0 + k]];
                    instanceScratch[instanceTotal + k] = InstanceData.From(in member.World, member.Color);
                }

                instanceTotal += run;
            }

            i0 += run;
        }

        instanceBase = 0;
        if (instanceTotal > 0)
        {
            instanceRing.BeginFrame();
            bool written;
            fixed (InstanceData* inst = instanceScratch)
                written = instanceRing.TryWrite(device, ctx, inst, (uint)(instanceTotal * sizeof(InstanceData)), (uint)sizeof(InstanceData), out instanceBase);

            // Without the upload every item draws on its own.
            if (!written)
            {
                for (var r = 0; r < runCount; r++)
                    runs[r].Instanced = false;
            }
        }

        // An instanced run is one draw. Any other run is one draw per item.
        for (var r = 0; r < runCount; r++)
            slotCount += runs[r].Instanced ? 1 : runs[r].Count;
    }

    private int slotCount;
    private int slotRun;
    private int slotWithin;

    private int DrawSlots()
    {
        slotRun = 0;
        slotWithin = 0;
        return slotCount;
    }

    // The slots come in order, once each. Returns the position of the slot's first item in the sorted order.
    private int SlotItem(int slot, out int run, out bool instanced, out int instanceStart)
    {
        ref var drawRun = ref runs[slotRun];
        instanced = drawRun.Instanced;
        instanceStart = drawRun.InstanceStart;
        if (instanced)
        {
            run = drawRun.Count;
            slotRun++;
            return drawRun.Start;
        }

        run = 1;
        var position = drawRun.Start + slotWithin;
        if (++slotWithin >= drawRun.Count)
        {
            slotWithin = 0;
            slotRun++;
        }

        return position;
    }

    // The caller holds the StateGuard.
    public void Execute(
        RenderDevice device,
        ID3D11DeviceContext* ctx,
        in FrameContext frame,
        RenderTarget sceneRt,
        DepthTarget privateDepth,
        ID3D11ShaderResourceView* sceneDepthSrv,
        ID3D11ShaderResourceView* opaqueDepthSrv,
        TranslucentOcclusion translucentOcclusion,
        ID3D11ShaderResourceView* worldHeightSrv,
        ID3D11ShaderResourceView* sceneStencilSrv,
        uint characterStencil,
        float topSurfaceThreshold,
        Vector4 worldHeightRegion,
        Vector4 depthCal,
        ShaderLibrary shaders,
        StateCache cache,
        RenderStats stats,
        bool wireframe,
        Draw3DLighting lighting,
        ID3D11ShaderResourceView* gameLitSrv = null,
        ID3D11ShaderResourceView* gameLitTranslucentSrv = null,
        ID3D11ShaderResourceView* gameLitDecalSrv = null,
        bool holdGameLit = false)
    {
        EnsureBuffers(device);
        currentCharacterStencil = sceneStencilSrv != null ? characterStencil : 0u; // 0 skips the stencil test

        if (order.Length < items.Length)
            order = new int[items.Length];
        for (var i = 0; i < itemCount; i++)
            order[i] = i;
        Array.Sort(keys, order, 0, itemCount);

        BuildRuns(device, ctx, shaders);

        UploadDynamic(device, ctx);
        var hasDynamic = lastHasDynamic;
        var dynVbOffset = lastDynVbOffset;
        var dynIbOffset = lastDynIbOffset;

        // DepthUv.zw must match the reversed-Z column rebuilt in NoireDraw3D.RenderMainScene.
        var frameData = new FrameCBData
        {
            ViewProj = Matrix4x4.Transpose(frame.ViewProj),
            InvViewProj = Matrix4x4.Transpose(frame.InvViewProj),
            EyePosTime = new Vector4(frame.EyePos, frame.Time),
            Viewport = new Vector4(sceneRt.Width, sceneRt.Height, 1f / sceneRt.Width, 1f / sceneRt.Height),
            DepthUv = new Vector4(frame.DepthUvScale.X, frame.DepthUvScale.Y, 0f, frame.NearPlane),
            // DepthCal.w = top-surface elevation band. 0 degrades HighestOnly decals to AllSurfaces.
            DepthCal = new Vector4(depthCal.X, depthCal.Y, depthCal.Z, worldHeightSrv != null ? topSurfaceThreshold : 0f),
            Ambient = new Vector4(lighting.AmbientColor, lighting.AmbientIntensity),
            LightDirIntensity = new Vector4(Vector3.Normalize(lighting.LightDirection), lighting.LightIntensity),
            LightColor = new Vector4(lighting.LightColor, 0f),
            WorldHeightRegion = worldHeightSrv != null ? worldHeightRegion : Vector4.Zero,
            DepthJitter = new Vector4(NoireDraw3D.DepthSampleJitterUv.X, NoireDraw3D.DepthSampleJitterUv.Y, sceneStencilSrv != null ? NoireDraw3D.WaterStencilBits : 0u, WaterSurfaceDepthSrv != 0 ? 1f : 0f),
        };
        frameCb!.UpdateConstant(ctx, in frameData);
        lastFrameData = frameData;

        var hasOpaque = false;
        var hasDepthWrites = false;
        for (var i = 0; i < itemCount; i++)
        {
            if (items[i].Mat.Bucket == 0)
            {
                hasOpaque = true;
                hasDepthWrites |= items[i].WritesPrivateDepth;
            }
        }

        // Bound only on frames with opaque content. A leftover depth must never read as valid.
        var dsv = (ID3D11DepthStencilView*)null;
        if (hasOpaque && privateDepth.EnsureSize(device, sceneRt.Width, sceneRt.Height))
            dsv = privateDepth.Dsv;
        lastPrivateDepthWritten = collectingForMainPass && dsv != null;

        var rtv = sceneRt.Rtv;
        ctx->OMSetRenderTargets(1, &rtv, dsv);

        var viewport = new D3D11_VIEWPORT { Width = sceneRt.Width, Height = sceneRt.Height, MaxDepth = 1f };
        ctx->RSSetViewports(1, &viewport);
        var scissor = new TerraFX.Interop.Windows.RECT { right = (int)sceneRt.Width, bottom = (int)sceneRt.Height };
        ctx->RSSetScissorRects(1, &scissor);

        var clear = stackalloc float[4];
        ctx->ClearRenderTargetView(rtv, clear);
        if (dsv != null)
            ctx->ClearDepthStencilView(dsv, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 0.0f, 0); // reversed-Z far = 0

        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        var cb = frameCb.Buffer;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        var ocb = objectCb!.Buffer;
        ctx->VSSetConstantBuffers(1, 1, &ocb);
        ctx->PSSetConstantBuffers(1, 1, &ocb);
        var acb = actorCb!.Buffer;
        ctx->PSSetConstantBuffers(2, 1, &acb); // b2: decal actor exclusion volumes
        var occ = occluderCb!.Buffer;
        ctx->PSSetConstantBuffers(3, 1, &occ); // b3: which game surfaces may hide a material
        UploadOccluders(ctx, null, null);
        OcclusionFilter? curFilter = null;
        OccluderVolume[]? curVolumes = null;
        ctx->PSSetShaderResources(2, 1, &worldHeightSrv); // t2: collision height map (null = off)
        ctx->PSSetShaderResources(3, 1, &sceneStencilSrv); // t3: game stencil (null = off)
        if (gameLitSrv != null)
            ctx->PSSetShaderResources(8, 1, &gameLitSrv);  // t8: the game-lit colour
        var pointClamp = cache.GetSampler(device, SamplerKey.PointClamp);
        ctx->PSSetSamplers(0, 1, &pointClamp);
        var linearWrap = cache.GetSampler(device, SamplerKey.LinearWrap);
        ctx->PSSetSamplers(1, 1, &linearWrap);

        var blendFactor = stackalloc float[4];

        ID3D11BlendState* curBlend = null;
        ID3D11DepthStencilState* curDepthState = null;
        ID3D11RasterizerState* curRaster = null;
        ShaderPipeline? curPipeline = null;
        nint curTexture = -1;
        nint curAux0 = -1;
        nint curAux1 = -1;
        nint curWaterSrv = -1, curDepthSrv = -1, curSurfaceSrv = -1;
        Mesh? curMesh = null;
        var dynBound = false;

        foreach (var tex in KeyedTextures)
            tex.Refresh(ctx);

        objectCbCacheValid = false;
        var wantedOpaqueDepth = false;
        var usedOpaqueDepth = false;
        var litTranslucentBound = false;
        var litDecalBound = false;

        for (int slot = 0, slots = DrawSlots(); slot < slots; slot++)
        {
            var i0 = SlotItem(slot, out var run, out var instanced, out var instanceStart);
            ref var item = ref items[order[i0]];
            var bucket = item.Mat.Bucket;

            // A decal's box is its SDF volume.
            if (wireframe && item.Mat.Domain == MaterialDomain.GroundDecal)
                continue;

            // Decals and translucent items read the colour of their own layer.
            if (bucket == 1 && !litDecalBound && gameLitDecalSrv != null)
            {
                ctx->PSSetShaderResources(8, 1, &gameLitDecalSrv);
                litDecalBound = true;
            }

            if (bucket == 2 && !litTranslucentBound && gameLitTranslucentSrv != null)
            {
                ctx->PSSetShaderResources(8, 1, &gameLitTranslucentSrv);
                litTranslucentBound = true;
            }

            var layerSrv = bucket switch { 0 => gameLitSrv, 1 => litDecalBound ? gameLitDecalSrv : null, _ => gameLitTranslucentSrv };
            var gameLit = item.GameLit && layerSrv != null;
            if (item.GameLit && !gameLit && holdGameLit && !item.Injected)
                continue;

            if (item.Injected && !NeedsCompanion(in item))
                continue;

            var pipeline = item.Injected
                ? shaders.GetInjectedCompanion(device, gameLit)
                : item.Mat.CustomPipeline != null
                ? gameLit ? shaders.GetCustomGameLit(device, item.Mat.CustomPipeline, instanced) : shaders.GetCustom(device, item.Mat.CustomPipeline, instanced)
                : shaders.GetStandard(device, item.Mat.Domain, item.Mat.Textured, instanced, opaqueDomain: bucket == 0, gameLit);
            if (pipeline == null)
            {
                continue;
            }

            var blendKey = bucket == 0 ? BlendKey.Opaque : item.Mat.Blend == BlendMode.Additive ? BlendKey.Additive : BlendKey.Premultiplied;
            var blend = cache.GetBlend(device, blendKey);
            if (blend != curBlend)
            {
                ctx->OMSetBlendState(blend, blendFactor, 0xFFFFFFFF);
                curBlend = blend;
            }

            var depthKey = bucket switch
            {
                0 => item.WritesPrivateDepth ? DepthKey.WriteGE : DepthKey.ReadGE,
                // Decals test the private depth through the ground device-z their pixel shader emits. They never write it.
                1 => DepthKey.ReadGE,
                _ => hasDepthWrites ? DepthKey.ReadGE : DepthKey.Disabled,
            };
            // Ignore also drops the world-depth SRV. WorldOnly keeps it.
            if (bucket == 2 && item.Mat.Depth is DepthMode.Ignore or DepthMode.WorldOnly)
                depthKey = DepthKey.Disabled;
            if (dsv == null)
                depthKey = DepthKey.Disabled;
            var depthState = cache.GetDepth(device, depthKey);
            if (depthState != curDepthState)
            {
                ctx->OMSetDepthStencilState(depthState, 0);
                curDepthState = depthState;
            }

            var rasterKey = wireframe ? RasterKey.Wire : item.Mat.Cull switch
            {
                CullMode.Front => RasterKey.CullFront,
                CullMode.None => RasterKey.TwoSided,
                _ => RasterKey.CullBack,
            };
            var raster = cache.GetRaster(device, rasterKey);
            if (raster != curRaster)
            {
                ctx->RSSetState(raster);
                curRaster = raster;
            }

            if (!ReferenceEquals(pipeline, curPipeline))
            {
                ctx->IASetInputLayout(pipeline.Layout);
                ctx->VSSetShader(pipeline.Vs, null, 0);
                ctx->PSSetShader(pipeline.Ps, null, 0);
                curPipeline = pipeline;
                curMesh = null;
                dynBound = false;
            }

            var filter = item.Occluders;
            var volumes = filter?.Resolved;
            if (!ReferenceEquals(filter, curFilter) || !ReferenceEquals(volumes, curVolumes))
            {
                UploadOccluders(ctx, filter, volumes);
                curFilter = filter;
                curVolumes = volumes;
            }

            // Sampling a null SRV returns 0: fully visible.
            nint wantWaterSrv = 0, wantSurfaceSrv = 0;
            var wantDepthSrv = item.Mat.Depth == DepthMode.Ignore && item.Mat.Domain != MaterialDomain.GroundDecal
                ? null
                : (ID3D11ShaderResourceView*)OcclusionSrv(in item.Mat, translucentOcclusion, (nint)sceneDepthSrv, (nint)opaqueDepthSrv, WaterSurfaceDepthSrv, ref wantedOpaqueDepth, ref usedOpaqueDepth, out wantWaterSrv, out wantSurfaceSrv);
            if ((nint)wantDepthSrv != curDepthSrv || wantWaterSrv != curWaterSrv || wantSurfaceSrv != curSurfaceSrv)
            {
                ctx->PSSetShaderResources(0, 1, &wantDepthSrv);
                var waterSrvs = stackalloc ID3D11ShaderResourceView*[2];
                waterSrvs[0] = (ID3D11ShaderResourceView*)wantWaterSrv;
                waterSrvs[1] = (ID3D11ShaderResourceView*)wantSurfaceSrv;
                ctx->PSSetShaderResources(6, 2, waterSrvs);
                curDepthSrv = (nint)wantDepthSrv;
                curWaterSrv = wantWaterSrv;
                curSurfaceSrv = wantSurfaceSrv;
            }

            if (item.Mat.Textured && item.Mat.TexSrv != curTexture)
            {
                var texSrv = (ID3D11ShaderResourceView*)item.Mat.TexSrv;
                ctx->PSSetShaderResources(1, 1, &texSrv);
                curTexture = item.Mat.TexSrv;
            }

            // Unbound when absent. A pipeline must never read what the previous draw left in the slot.
            if (item.Mat.AuxSrv0 != curAux0)
            {
                var auxSrv = (ID3D11ShaderResourceView*)item.Mat.AuxSrv0;
                ctx->PSSetShaderResources(4, 1, &auxSrv);
                curAux0 = item.Mat.AuxSrv0;
            }

            if (item.Mat.AuxSrv1 != curAux1)
            {
                var auxSrv = (ID3D11ShaderResourceView*)item.Mat.AuxSrv1;
                ctx->PSSetShaderResources(5, 1, &auxSrv);
                curAux1 = item.Mat.AuxSrv1;
            }

            uint indexCount;
            int startIndex, baseVertex;
            if (item.Mesh != null)
            {
                if (!ReferenceEquals(item.Mesh, curMesh))
                {
                    var vb = item.Mesh.Vb;
                    if (vb == null)
                    {
                        stats.DisposedAssetDraws++;
                        continue;
                    }

                    uint stride = (uint)sizeof(Vertex3D), offset = 0;
                    ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
                    ctx->IASetIndexBuffer(item.Mesh.Ib, item.Mesh.IndexFormat, 0);
                    curMesh = item.Mesh;
                    dynBound = false;
                }

                indexCount = (uint)item.Mesh.IndexCount;
                startIndex = 0;
                baseVertex = 0;
            }
            else
            {
                if (!hasDynamic)
                {
                    continue;
                }

                if (!dynBound)
                {
                    var vb = dynVertexRing.Buffer;
                    uint stride = (uint)sizeof(Vertex3D);
                    ctx->IASetVertexBuffers(0, 1, &vb, &stride, &dynVbOffset);
                    ctx->IASetIndexBuffer(dynIndexRing.Buffer, DXGI_FORMAT.DXGI_FORMAT_R16_UINT, dynIbOffset);
                    curMesh = null;
                    dynBound = true;
                }

                indexCount = (uint)item.DynIndexCount;
                startIndex = item.DynStartIndex;
                baseVertex = 0;
            }

            if (instanced)
            {
                var instOffset = instanceBase + (uint)(instanceStart * sizeof(InstanceData));
                var instVb = instanceRing.Buffer;
                uint instStride = (uint)sizeof(InstanceData);
                ctx->IASetVertexBuffers(1, 1, &instVb, &instStride, &instOffset);

                var params2 = item.Mat.SurfaceParams;
                if (!objectCbCacheValid || item.Mat.Params0 != objectCbParams0 || item.Mat.Params1 != objectCbParams1 || params2 != objectCbParams2
                    || item.Mat.Occlusion != objectCbParams3 || item.Mat.OccludedFade != objectCbOccludedFade)
                {
                    var objData = new ObjectCBData
                    {
                        World = Matrix4x4.Identity,
                        InvWorld = Matrix4x4.Identity,
                        BaseColor = new Vector4(1f, 1f, 1f, 1f),
                        Params0 = item.Mat.Params0,
                        Params1 = item.Mat.Params1,
                        Params2 = params2,
                        OutlineColor = item.Mat.OccludedFade,
                        Params3 = item.Mat.Occlusion,
                    };
                    objectCb.UpdateConstant(ctx, in objData);
                    stats.ObjectCbUpdates++;
                    objectCbCacheValid = true;
                    objectCbParams0 = item.Mat.Params0;
                    objectCbParams1 = item.Mat.Params1;
                    objectCbParams2 = params2;
                    objectCbParams3 = item.Mat.Occlusion;
                    objectCbOccludedFade = item.Mat.OccludedFade;
                }

                ctx->DrawIndexedInstanced(indexCount, (uint)run, (uint)startIndex, baseVertex, 0);
                stats.DrawCalls++;
                stats.Batches++;
                stats.Instances += run;
                stats.Triangles += (int)(indexCount / 3) * run;
            }
            else
            {
                Matrix4x4 invWorld = Matrix4x4.Identity;
                if (item.Mat.Domain == MaterialDomain.GroundDecal && !Matrix4x4.Invert(item.World, out invWorld))
                    invWorld = Matrix4x4.Identity;

                var objData = new ObjectCBData
                {
                    World = Matrix4x4.Transpose(item.World),
                    InvWorld = Matrix4x4.Transpose(invWorld),
                    BaseColor = item.Color,
                    Params0 = item.Mat.Params0,
                    Params1 = item.Mat.Params1,
                    // Decals: x = projection mode, y = box top world Y, z = outline reference footprint scale.
                    Params2 = item.Mat.Domain == MaterialDomain.GroundDecal
                        ? new Vector4(item.Mat.ProjectionMode, BoxTopY(in item.World), item.Mat.OutlineScaleRef, 0f)
                        : item.Mat.SurfaceParams,
                    OutlineColor = item.Mat.Domain == MaterialDomain.GroundDecal ? item.Mat.DecalOutlineColor : item.Mat.OccludedFade,
                    Params3 = item.Mat.Occlusion,
                };
                objectCb.UpdateConstant(ctx, in objData);
                stats.ObjectCbUpdates++;
                objectCbCacheValid = false;

                if (item.Mat.Domain == MaterialDomain.GroundDecal)
                    UploadActorVolumes(ctx, item.ExcludeVolumes);

                ctx->DrawIndexed(indexCount, (uint)startIndex, baseVertex);
                stats.DrawCalls++;
                stats.Batches++;
                stats.Triangles += (int)(indexCount / 3);
            }
        }

        if (collectingForMainPass)
        {
            LastWantedOpaqueDepth = wantedOpaqueDepth;
            LastUsedOpaqueDepth = usedOpaqueDepth;
        }

        if (gameLitSrv != null || litTranslucentBound || litDecalBound)
        {
            ID3D11ShaderResourceView* nullSrv = null;
            ctx->PSSetShaderResources(8, 1, &nullSrv);
        }
    }

    // After Execute, on the same target. The caller holds the StateGuard.
    public void RenderGazeProbes(RenderDevice device, ID3D11DeviceContext* ctx, GazeProbe probe, in FrameContext frame, RenderTarget sceneRt,
        ID3D11ShaderResourceView* gameDepthSrv, ID3D11ShaderResourceView* layerDepthSrv, ShaderLibrary shaders, StateCache cache)
    {
        if (frameCb == null || objectCb == null)
            return;

        probe.Execute(device, ctx, in frame, in lastFrameData, frameCb, objectCb, sceneRt, gameDepthSrv, layerDepthSrv, shaders, cache);
        objectCbCacheValid = false;
    }

    // After Execute, on the same target. The caller holds the StateGuard.
    public void RenderOcclusionProbes(RenderDevice device, ID3D11DeviceContext* ctx, OcclusionCuller culler, RenderTarget sceneRt, ID3D11ShaderResourceView* depthSrv, ShaderLibrary shaders, StateCache cache)
    {
        if (!culler.HasQueued || frameCb == null || objectCb == null || depthSrv == null)
            return;

        var pipeline = shaders.GetOcclusionProbe(device);
        if (pipeline == null)
            return;

        probeCube ??= new Mesh(MeshBuilder.Box(), name: "Occlusion.UnitBox");
        var vb = probeCube.Vb;
        if (vb == null)
            return;

        var rtv = sceneRt.Rtv;
        ctx->OMSetRenderTargets(1, &rtv, null);
        var viewport = new D3D11_VIEWPORT { Width = sceneRt.Width, Height = sceneRt.Height, MaxDepth = 1f };
        ctx->RSSetViewports(1, &viewport);
        var scissor = new TerraFX.Interop.Windows.RECT { right = (int)sceneRt.Width, bottom = (int)sceneRt.Height };
        ctx->RSSetScissorRects(1, &scissor);

        // The probe outputs zero: premultiplied blending leaves the target as it was.
        var blendFactor = stackalloc float[4];
        ctx->OMSetBlendState(cache.GetBlend(device, BlendKey.Premultiplied), blendFactor, 0xFFFFFFFF);
        ctx->OMSetDepthStencilState(cache.GetDepth(device, DepthKey.Disabled), 0);
        ctx->RSSetState(cache.GetRaster(device, RasterKey.TwoSided));

        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->IASetInputLayout(pipeline.Layout);
        ctx->VSSetShader(pipeline.Vs, null, 0);
        ctx->PSSetShader(pipeline.Ps, null, 0);
        var cb = frameCb.Buffer;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        var ocb = objectCb.Buffer;
        ctx->VSSetConstantBuffers(1, 1, &ocb);
        ctx->PSSetConstantBuffers(1, 1, &ocb);
        var pointClamp = cache.GetSampler(device, SamplerKey.PointClamp);
        ctx->PSSetSamplers(0, 1, &pointClamp);
        ctx->PSSetShaderResources(0, 1, &depthSrv);

        uint stride = (uint)sizeof(Vertex3D), offset = 0;
        ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
        ctx->IASetIndexBuffer(probeCube.Ib, probeCube.IndexFormat, 0);

        culler.Execute(device, ctx, objectCb, (uint)probeCube.IndexCount);

        ID3D11ShaderResourceView* nullSrv = null;
        ctx->PSSetShaderResources(0, 1, &nullSrv);
    }

    // The whole layer's nearest surface for the temporal resolve, decals left out. The caller holds the StateGuard.
    public bool RenderLayerDepth(RenderDevice device, ID3D11DeviceContext* ctx, DepthTarget target, uint width, uint height, in Matrix4x4 viewProj, ShaderLibrary shaders, StateCache cache)
    {
        if (!collectingForMainPass || frameCb == null || objectCb == null || !target.EnsureSize(device, width, height) || target.Dsv == null)
            return false;

        var pipeline = shaders.GetOutlineMaskMesh(device);
        var instancedPipeline = shaders.GetOutlineMaskMesh(device, instanced: true);
        if (pipeline == null)
            return false;

        var frameData = new FrameCBData { ViewProj = Matrix4x4.Transpose(viewProj) };
        frameCb.UpdateConstant(ctx, in frameData);

        ctx->OMSetRenderTargets(0, null, target.Dsv);
        ctx->ClearDepthStencilView(target.Dsv, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 0f, 0);
        var viewport = new D3D11_VIEWPORT { Width = width, Height = height, MaxDepth = 1f };
        ctx->RSSetViewports(1, &viewport);
        var scissor = new TerraFX.Interop.Windows.RECT { right = (int)width, bottom = (int)height };
        ctx->RSSetScissorRects(1, &scissor);
        ctx->OMSetDepthStencilState(cache.GetDepth(device, DepthKey.WriteGE), 0);
        ctx->RSSetState(cache.GetRaster(device, RasterKey.TwoSided));

        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->PSSetShader(null, null, 0);
        var cb = frameCb.Buffer;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        var ocb = objectCb.Buffer;
        ctx->VSSetConstantBuffers(1, 1, &ocb);

        Mesh? curMesh = null;
        ShaderPipeline? curPipeline = null;
        var dynBound = false;
        var identityWritten = false;
        for (int slot = 0, slots = DrawSlots(); slot < slots; slot++)
        {
            var i0 = SlotItem(slot, out var run, out var instanced, out var instanceStart);
            ref var item = ref items[order[i0]];
            if (item.Mat.Domain == MaterialDomain.GroundDecal)
                continue;

            instanced &= instancedPipeline != null && item.Mesh != null;
            var wanted = instanced ? instancedPipeline! : pipeline;
            if (!ReferenceEquals(wanted, curPipeline))
            {
                ctx->IASetInputLayout(wanted.Layout);
                ctx->VSSetShader(wanted.Vs, null, 0);
                curPipeline = wanted;
                curMesh = null;
                dynBound = false;
            }

            uint indexCount;
            int startIndex;
            if (item.Mesh != null)
            {
                var vb = item.Mesh.Vb;
                if (vb == null)
                    continue;

                if (!ReferenceEquals(item.Mesh, curMesh))
                {
                    uint stride = (uint)sizeof(Vertex3D), offset = 0;
                    ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
                    ctx->IASetIndexBuffer(item.Mesh.Ib, item.Mesh.IndexFormat, 0);
                    curMesh = item.Mesh;
                    dynBound = false;
                }

                indexCount = (uint)item.Mesh.IndexCount;
                startIndex = 0;
            }
            else
            {
                if (!lastHasDynamic)
                    continue;

                if (!dynBound)
                {
                    var vb = dynVertexRing.Buffer;
                    uint stride = (uint)sizeof(Vertex3D);
                    var vbOffset = lastDynVbOffset;
                    ctx->IASetVertexBuffers(0, 1, &vb, &stride, &vbOffset);
                    ctx->IASetIndexBuffer(dynIndexRing.Buffer, DXGI_FORMAT.DXGI_FORMAT_R16_UINT, lastDynIbOffset);
                    curMesh = null;
                    dynBound = true;
                }

                indexCount = (uint)item.DynIndexCount;
                startIndex = item.DynStartIndex;
            }

            if (instanced)
            {
                var instVb = instanceRing.Buffer;
                uint instStride = (uint)sizeof(InstanceData);
                var instOffset = instanceBase + (uint)(instanceStart * sizeof(InstanceData));
                ctx->IASetVertexBuffers(1, 1, &instVb, &instStride, &instOffset);
                if (!identityWritten)
                {
                    var identity = new ObjectCBData { World = Matrix4x4.Identity, InvWorld = Matrix4x4.Identity };
                    objectCb.UpdateConstant(ctx, in identity);
                    identityWritten = true;
                }

                ctx->DrawIndexedInstanced(indexCount, (uint)run, (uint)startIndex, 0, 0);
                continue;
            }

            // A run the upload could not carry draws its members one by one.
            for (var k = 0; k < run; k++)
            {
                var objData = new ObjectCBData { World = Matrix4x4.Transpose(items[order[i0 + k]].World), InvWorld = Matrix4x4.Identity };
                objectCb.UpdateConstant(ctx, in objData);
                identityWritten = false;
                ctx->DrawIndexed(indexCount, (uint)startIndex, 0);
            }
        }

        objectCbCacheValid = false;
        ctx->OMSetRenderTargets(0, null, null);
        return true;
    }

    // The caller holds the StateGuard.
    public void ProjectOpaqueDepth(
        RenderDevice device,
        ID3D11DeviceContext* ctx,
        in FrameContext frame,
        ID3D11DepthStencilView* externalDsv,
        uint viewportWidth,
        uint viewportHeight,
        ShaderLibrary shaders,
        StateCache cache,
        RenderStats stats)
    {
        if (externalDsv == null || viewportWidth == 0 || viewportHeight == 0 || itemCount == 0)
            return;

        EnsureBuffers(device);

        // The composite rebound the constant buffers after Execute.
        var frameData = new FrameCBData
        {
            ViewProj = Matrix4x4.Transpose(frame.ViewProj),
            InvViewProj = Matrix4x4.Transpose(frame.InvViewProj),
            EyePosTime = new Vector4(frame.EyePos, frame.Time),
            Viewport = new Vector4(frame.ViewportSize.X, frame.ViewportSize.Y, 1f / frame.ViewportSize.X, 1f / frame.ViewportSize.Y),
            DepthUv = new Vector4(frame.DepthUvScale.X, frame.DepthUvScale.Y, 0f, frame.NearPlane),
            DepthCal = Vector4.Zero,
            Ambient = Vector4.Zero,
            LightDirIntensity = new Vector4(0f, 1f, 0f, 0f),
            LightColor = Vector4.Zero,
        };
        frameCb!.UpdateConstant(ctx, in frameData);

        ctx->OMSetRenderTargets(0, null, externalDsv);

        var viewport = new D3D11_VIEWPORT { Width = viewportWidth, Height = viewportHeight, MaxDepth = 1f };
        ctx->RSSetViewports(1, &viewport);
        var scissor = new TerraFX.Interop.Windows.RECT { right = (int)viewportWidth, bottom = (int)viewportHeight };
        ctx->RSSetScissorRects(1, &scissor);

        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        var cb = frameCb.Buffer;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        var ocb = objectCb!.Buffer;
        ctx->VSSetConstantBuffers(1, 1, &ocb);

        var blendFactor = stackalloc float[4];
        ctx->OMSetBlendState(cache.GetBlend(device, BlendKey.Opaque), blendFactor, 0xFFFFFFFF);
        ctx->OMSetDepthStencilState(cache.GetDepth(device, DepthKey.WriteGE), 0);
        ctx->PSSetShader(null, null, 0);

        ID3D11RasterizerState* curRaster = null;
        ShaderPipeline? curPipeline = null;
        Mesh? curMesh = null;

        var identityWritten = false;
        for (int slot = 0, slots = DrawSlots(); slot < slots; slot++)
        {
            var i0 = SlotItem(slot, out var run, out var instanced, out var instanceStart);
            ref var item = ref items[order[i0]];
            if (item.Mat.Bucket != 0 || !item.WritesPrivateDepth || item.Mesh == null)
                continue;

            var vb = item.Mesh.Vb;
            if (vb == null)
                continue;

            var pipeline = shaders.GetStandard(device, MaterialDomain.Unlit, textured: false, instanced, opaqueDomain: true);
            if (pipeline == null)
                return;

            if (!ReferenceEquals(pipeline, curPipeline))
            {
                ctx->IASetInputLayout(pipeline.Layout);
                ctx->VSSetShader(pipeline.Vs, null, 0);
                curPipeline = pipeline;
                curMesh = null;
            }

            var rasterKey = item.Mat.Cull switch
            {
                CullMode.Front => RasterKey.CullFront,
                CullMode.None => RasterKey.TwoSided,
                _ => RasterKey.CullBack,
            };
            var raster = cache.GetRaster(device, rasterKey);
            if (raster != curRaster)
            {
                ctx->RSSetState(raster);
                curRaster = raster;
            }

            if (!ReferenceEquals(item.Mesh, curMesh))
            {
                uint stride = (uint)sizeof(Vertex3D), offset = 0;
                ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
                ctx->IASetIndexBuffer(item.Mesh.Ib, item.Mesh.IndexFormat, 0);
                curMesh = item.Mesh;
            }

            if (instanced)
            {
                var instVb = instanceRing.Buffer;
                uint instStride = (uint)sizeof(InstanceData);
                var instOffset = instanceBase + (uint)(instanceStart * sizeof(InstanceData));
                ctx->IASetVertexBuffers(1, 1, &instVb, &instStride, &instOffset);
                if (!identityWritten)
                {
                    // Depth only: the vertex shader reads the world from the instance and nothing else matters.
                    var identity = new ObjectCBData { World = Matrix4x4.Identity, InvWorld = Matrix4x4.Identity, BaseColor = Vector4.One };
                    objectCb.UpdateConstant(ctx, in identity);
                    identityWritten = true;
                }

                ctx->DrawIndexedInstanced((uint)item.Mesh.IndexCount, (uint)run, 0, 0, 0);
                stats.DrawCalls++;
                continue;
            }

            var objData = new ObjectCBData
            {
                World = Matrix4x4.Transpose(item.World),
                InvWorld = Matrix4x4.Identity,
                BaseColor = item.Color,
                Params0 = item.Mat.Params0,
                Params1 = item.Mat.Params1,
                Params2 = item.Mat.SurfaceParams,
            };
            objectCb.UpdateConstant(ctx, in objData);
            identityWritten = false;

            ctx->DrawIndexed((uint)item.Mesh.IndexCount, 0, 0);
            stats.DrawCalls++;
        }

        objectCbCacheValid = false;
    }

    // On false the caller must leave the height-map SRV unbound. The target is only cleared on the drawing path.
    public bool RenderWorldHeight(
        RenderDevice device,
        ID3D11DeviceContext* ctx,
        Mesh collisionMesh,
        Vector3 meshCenter,
        Matrix4x4 heightMatrix,
        float heightCeiling,
        RenderTarget target,
        ShaderLibrary shaders,
        StateCache cache,
        RenderStats stats)
    {
        if (collisionMesh == null || target.Rtv == null || target.Width == 0 || target.Height == 0)
            return false;

        var vb = collisionMesh.Vb;
        if (vb == null || collisionMesh.IndexCount == 0)
            return false;

        var pipeline = shaders.GetWorldHeight(device);
        if (pipeline == null)
            return false;

        EnsureBuffers(device);

        var frameData = new FrameCBData
        {
            ViewProj = Matrix4x4.Transpose(heightMatrix),
            DepthCal = new Vector4(heightCeiling, 0f, 0f, 0f), // x = ceiling
        };
        frameCb!.UpdateConstant(ctx, in frameData);

        var objData = new ObjectCBData
        {
            World = Matrix4x4.Transpose(Matrix4x4.CreateTranslation(meshCenter)), // verts are relative to the region centre
            InvWorld = Matrix4x4.Identity,
            BaseColor = Vector4.One,
        };
        objectCb!.UpdateConstant(ctx, in objData);

        var rtv = target.Rtv;
        ctx->OMSetRenderTargets(1, &rtv, null);
        var clear = stackalloc float[4] { -1e30f, -1e30f, -1e30f, -1e30f };
        ctx->ClearRenderTargetView(rtv, clear);

        var viewport = new D3D11_VIEWPORT { Width = target.Width, Height = target.Height, MaxDepth = 1f };
        ctx->RSSetViewports(1, &viewport);
        var scissor = new TerraFX.Interop.Windows.RECT { right = (int)target.Width, bottom = (int)target.Height };
        ctx->RSSetScissorRects(1, &scissor);

        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        var cb = frameCb.Buffer;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        // The PS slots otherwise hold the game's buffers.
        ctx->PSSetConstantBuffers(0, 1, &cb);
        var ocb = objectCb.Buffer;
        ctx->VSSetConstantBuffers(1, 1, &ocb);

        ctx->IASetInputLayout(pipeline.Layout);
        ctx->VSSetShader(pipeline.Vs, null, 0);
        ctx->PSSetShader(pipeline.Ps, null, 0);

        var blendFactor = stackalloc float[4];
        ctx->OMSetBlendState(cache.GetBlend(device, BlendKey.Max), blendFactor, 0xFFFFFFFF); // keep the highest Y per texel
        ctx->OMSetDepthStencilState(cache.GetDepth(device, DepthKey.Disabled), 0);
        ctx->RSSetState(cache.GetRaster(device, RasterKey.TwoSided)); // collision winding is arbitrary

        uint stride = (uint)sizeof(Vertex3D), offset = 0;
        ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
        ctx->IASetIndexBuffer(collisionMesh.Ib, collisionMesh.IndexFormat, 0);
        ctx->DrawIndexed((uint)collisionMesh.IndexCount, 0, 0);
        stats.DrawCalls++;
        return true;
    }

    // maskRt: rgb = colour, a = coverage. visRt: in front of the game world or not.
    public void RenderOutlineMask(
        RenderDevice device,
        ID3D11DeviceContext* ctx,
        in FrameContext frame,
        RenderTarget maskRt,
        RenderTarget visRt,
        DepthTarget privateDepth,
        bool privateDepthValid,
        ID3D11ShaderResourceView* sceneDepthSrv,
        ID3D11ShaderResourceView* opaqueDepthSrv,
        TranslucentOcclusion translucentOcclusion,
        Vector4 depthCal,
        ShaderLibrary shaders,
        StateCache cache,
        RenderStats stats)
    {
        if (!hasOutlined || itemCount == 0 || maskRt.Rtv == null || visRt.Rtv == null)
            return;

        EnsureBuffers(device);

        // The composite may have rebound b0.
        var frameData = new FrameCBData
        {
            ViewProj = Matrix4x4.Transpose(frame.ViewProj),
            InvViewProj = Matrix4x4.Transpose(frame.InvViewProj),
            EyePosTime = new Vector4(frame.EyePos, frame.Time),
            Viewport = new Vector4(maskRt.Width, maskRt.Height, 1f / maskRt.Width, 1f / maskRt.Height),
            DepthUv = new Vector4(frame.DepthUvScale.X, frame.DepthUvScale.Y, 0f, frame.NearPlane),
            DepthCal = depthCal,
            Ambient = Vector4.Zero,
            LightDirIntensity = new Vector4(0f, 1f, 0f, 0f),
            LightColor = Vector4.Zero,
        };
        frameCb!.UpdateConstant(ctx, in frameData);

        var dsv = privateDepthValid ? privateDepth.Dsv : null;
        var rtvs = stackalloc ID3D11RenderTargetView*[2] { maskRt.Rtv, visRt.Rtv };
        ctx->OMSetRenderTargets(2, rtvs, dsv);

        var viewport = new D3D11_VIEWPORT { Width = maskRt.Width, Height = maskRt.Height, MaxDepth = 1f };
        ctx->RSSetViewports(1, &viewport);
        var scissor = new TerraFX.Interop.Windows.RECT { right = (int)maskRt.Width, bottom = (int)maskRt.Height };
        ctx->RSSetScissorRects(1, &scissor);

        var clear = stackalloc float[4];
        ctx->ClearRenderTargetView(maskRt.Rtv, clear);
        ctx->ClearRenderTargetView(visRt.Rtv, clear);

        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        var cb = frameCb.Buffer;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        var ocb = objectCb!.Buffer;
        ctx->VSSetConstantBuffers(1, 1, &ocb);
        ctx->PSSetConstantBuffers(1, 1, &ocb);
        var acb = actorCb!.Buffer;
        ctx->PSSetConstantBuffers(2, 1, &acb);
        var pointClamp = cache.GetSampler(device, SamplerKey.PointClamp);
        ctx->PSSetSamplers(0, 1, &pointClamp);

        var blendFactor = stackalloc float[4];
        ctx->OMSetBlendState(cache.GetBlend(device, BlendKey.Opaque), blendFactor, 0xFFFFFFFF);

        ID3D11RasterizerState* curRaster = null;
        ID3D11DepthStencilState* curDepthState = null;
        Mesh? curMesh = null;
        nint curWaterSrv = -1, curDepthSrv = -1;
        var wantedOpaqueDepth = false;
        var usedOpaqueDepth = false;

        var pipeline = shaders.GetOutlineMaskMesh(device);
        if (pipeline != null)
        {
            ctx->IASetInputLayout(pipeline.Layout);
            ctx->VSSetShader(pipeline.Vs, null, 0);
            ctx->PSSetShader(pipeline.Ps, null, 0);
        }

        for (var i = 0; pipeline != null && i < itemCount; i++)
        {
            ref var item = ref items[i];
            if (item.OutlineColor.W <= 0f || item.Mesh == null || item.Mat.Domain == MaterialDomain.GroundDecal)
                continue;

            // Occlusion comes from the visibility target. The outline must not fragment behind a fence.
            var depthState = cache.GetDepth(device, DepthKey.Disabled);
            if (depthState != curDepthState)
            {
                ctx->OMSetDepthStencilState(depthState, 0);
                curDepthState = depthState;
            }

            nint wantWaterSrv = 0;
            var wantDepthSrv = item.Mat.Depth == DepthMode.Ignore
                ? null
                : (ID3D11ShaderResourceView*)OcclusionSrv(in item.Mat, translucentOcclusion, (nint)sceneDepthSrv, (nint)opaqueDepthSrv, ref wantedOpaqueDepth, ref usedOpaqueDepth, out wantWaterSrv);
            if ((nint)wantDepthSrv != curDepthSrv || wantWaterSrv != curWaterSrv)
            {
                ctx->PSSetShaderResources(0, 1, &wantDepthSrv);
                var waterSrv = (ID3D11ShaderResourceView*)wantWaterSrv;
                ctx->PSSetShaderResources(6, 1, &waterSrv);
                curDepthSrv = (nint)wantDepthSrv;
                curWaterSrv = wantWaterSrv;
            }

            var rasterKey = item.Mat.Cull switch
            {
                CullMode.Front => RasterKey.CullFront,
                CullMode.None => RasterKey.TwoSided,
                _ => RasterKey.CullBack,
            };
            var raster = cache.GetRaster(device, rasterKey);
            if (raster != curRaster)
            {
                ctx->RSSetState(raster);
                curRaster = raster;
            }

            var vb = item.Mesh.Vb;
            if (vb == null)
                continue;

            if (!ReferenceEquals(item.Mesh, curMesh))
            {
                uint stride = (uint)sizeof(Vertex3D), offset = 0;
                ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
                ctx->IASetIndexBuffer(item.Mesh.Ib, item.Mesh.IndexFormat, 0);
                curMesh = item.Mesh;
            }

            var objData = new ObjectCBData
            {
                World = Matrix4x4.Transpose(item.World),
                InvWorld = Matrix4x4.Identity,
                BaseColor = item.OutlineColor,
                Params0 = item.Mat.Params0,
                Params1 = item.Mat.Params1,
                Params2 = new Vector4(item.Injected ? 1f : 0f, 0f, 0f, 0f),
            };
            objectCb!.UpdateConstant(ctx, in objData);

            ctx->DrawIndexed((uint)item.Mesh.IndexCount, 0, 0);
            stats.DrawCalls++;
        }

        ctx->OMSetRenderTargets(2, rtvs, null);
        ID3D11ShaderResourceView* nullSrv = null;
        ctx->PSSetShaderResources(0, 1, &nullSrv);
        ctx->PSSetShaderResources(6, 1, &nullSrv);
        ctx->PSSetShaderResources(7, 1, &nullSrv);
    }

    private void UploadActorVolumes(ID3D11DeviceContext* ctx, IReadOnlyList<ExcludeVolume>? vols)
    {
        var actorData = ActorVolumes(vols, currentCharacterStencil);
        actorCb!.UpdateConstant(ctx, in actorData);
    }

    // The volumes a decal leaves characters out of, as its shader reads them.
    internal static ActorCBData ActorVolumes(IReadOnlyList<ExcludeVolume>? vols, uint characterStencil)
    {
        var actorData = new ActorCBData();
        var n = vols == null ? 0 : Math.Min(vols.Count, MaxActorVolumes);
        for (var i = 0; i < n; i++)
        {
            var v = vols![i];
            actorData.Actors[i * 4 + 0] = v.Position.X;
            actorData.Actors[i * 4 + 1] = v.Position.Z;
            actorData.Actors[i * 4 + 2] = v.Radius;
            actorData.Actors[i * 4 + 3] = 0f;
        }

        actorData.ActorCount = (uint)n;
        actorData.CharacterStencil = characterStencil;
        return actorData;
    }

    private void EnsureBuffers(RenderDevice device)
    {
        frameCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(FrameCBData));
        objectCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(ObjectCBData));
        actorCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(ActorCBData));
        occluderCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(OccluderCBData));
    }

    private void UploadOccluders(ID3D11DeviceContext* ctx, OcclusionFilter? filter, OccluderVolume[]? volumes)
    {
        var data = new OccluderCBData
        {
            Mode = OccluderCBData.WorldHides | OccluderCBData.CharactersHide,
            CharacterStencil = currentCharacterStencil,
        };

        if (filter != null)
        {
            data.Mode = (filter.World ? OccluderCBData.WorldHides : 0u)
                        | (filter.Characters ? OccluderCBData.CharactersHide : 0u)
                        | (filter.Listed == OccluderListing.Hide ? OccluderCBData.ListedHide : 0u);

            var count = volumes == null ? 0 : Math.Min(volumes.Length, OcclusionFilter.MaxVolumes);
            data.Count = (uint)count;
            for (var i = 0; i < count; i++)
            {
                ref readonly var v = ref volumes![i];
                data.A[i * 4] = v.Center.X;
                data.A[(i * 4) + 1] = v.Center.Y;
                data.A[(i * 4) + 2] = v.Center.Z;
                data.A[(i * 4) + 3] = v.Cylinder ? 1f : 0f;
                data.B[i * 4] = v.HalfExtents.X;
                data.B[(i * 4) + 1] = v.HalfExtents.Y;
                data.B[(i * 4) + 2] = v.HalfExtents.Z;
                data.B[(i * 4) + 3] = v.CharacterOnly ? 1f : 0f;
            }
        }

        occluderCb!.UpdateConstant(ctx, in data);
    }

    public void Dispose()
    {
        frameCb?.Dispose();
        frameCb = null;
        objectCb?.Dispose();
        objectCb = null;
        actorCb?.Dispose();
        actorCb = null;
        occluderCb?.Dispose();
        occluderCb = null;
        instanceRing.Dispose();
        dynVertexRing.Dispose();
        dynIndexRing.Dispose();
        probeCube?.Dispose();
        probeCube = null;
        itemCount = 0;
    }
}
