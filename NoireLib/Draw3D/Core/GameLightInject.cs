using NoireLib.Draw3D.Enums;
using NoireLib.Draw3D.Geometry;
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// The game's g_LightParam (pointlighting, 392 bytes) as floats. Layout read from the shader's reflection.
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct LightParamData
{
    public const int Floats = 100;

    public fixed float Values[Floats];
}

// The game's g_CameraParameter (944 bytes) as floats, for its characters drawn into a light's shadow map. Layout read
// from the shaders' reflection; matrices row_major, applied to column vectors.
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CameraParameterData
{
    public const int Floats = 236;

    public fixed float Values[Floats];
}

// The game's g_OmniShadowParam[2] (672 bytes) as floats: per map (static, dynamic), four face matrices from view space
// to the atlas, a resolution, and four face rectangles.
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct OmniShadowParamData
{
    public const int Floats = GameDrawCapture.OmniShadowParamFloats;

    public fixed float Values[Floats];
}

// LightShadowDepth.hlsl's b0.
[StructLayout(LayoutKind.Sequential)]
internal struct ShadowDepthCBData
{
    public Matrix4x4 WorldToClip;
}

// What a light draw reads, from the game's frame or from the replay: the views each template role maps to, the game's
// common and camera constants, and where it draws.
internal struct LightInputs
{
    public nint Depth;
    public nint Occlusion;
    public nint TypeBuffer;
    public nint GBuffer0, GBuffer1, GBuffer2, GBuffer3, GBuffer4;
    public nint Common;
    public nint Camera;
    public D3D11_VIEWPORT Viewport;
    public uint Width;
    public uint Height;

    public readonly nint GBuffer(int index) => index switch
    {
        0 => GBuffer0,
        1 => GBuffer1,
        2 => GBuffer2,
        3 => GBuffer3,
        4 => GBuffer4,
        _ => 0,
    };
}

// Draw3D lights drawn with the game's own light shader: in the game's frame before its composite, so the world and its
// characters are lit, and in the replay, so replayed objects are. Per light: Draw3D's sphere around the range, back
// faces, no depth test, and the game's pixel shader learnt from its own lights (GameDrawCapture.LightTemplate) adding
// into the two textures the composite reads.
//
// A shadowed light is shaded as the game shades its lamps: the game's own mask shader renders a screen shadow mask from
// the light's shadow map, laid out as the game lays out its own (OmniShadowLayout: four faces in one atlas, the game's
// index table, its face size and its depth comparison), then the game's shadowed variant multiplies the light by it.
// Each light has two maps. The world one holds the game's background objects near the light (GameShadowWorld, read from
// the scene graph, so what stands out of view shades too) and is redrawn when the light, an object or a model changed.
// The frame one is a copy of it each frame, over which go the characters, the game's own G-buffer draws run once more
// per face with the face's projection in place of the camera's, and Draw3D's casters. Render thread only.
internal sealed unsafe class GameLightInject : IDisposable
{
    internal readonly record struct Item(Vector3 Position, Vector3 Color, float Intensity, float Range, float Specular, bool CastShadows = false,
        LightShadowCasters Casters = LightShadowCasters.All)
    {
        public bool Casts(LightShadowCasters casters) => CastShadows && (Casters & casters) != 0;
    }

    internal readonly record struct Caster(Mesh Mesh, Matrix4x4 World);

    // A sphere of 24 slices and 16 stacks sits within 2% of its radius: 1.1 covers the round range.
    private const float VolumeScale = 1.1f;

    // g_LightParam offsets in floats.
    private const int Position = 0;
    private const int DiffuseColor = 8;
    private const int SpecularColor = 12;
    private const int Attenuation = 16;
    private const int ClipMin = 20;
    private const int ClipMax = 24;
    private const int WorldViewInverse = 52;
    private const int FadeStatic = 96;
    private const int FadeDynamic = 97;

    private const float OpenClip = 1e9f;

    // A shadow map's near plane, and the slope bias its depth is drawn with against acne.
    private const float ShadowNear = 0.05f;
    private const float ShadowSlopeBias = 1.5f;

    // The two maps of g_OmniShadowParam: the world's, then what moves.
    private const int OmniMaps = 2;

    // World maps redrawn in one frame at most: thirty lights spawned at once spread their first maps over frames, a
    // light without one shining unshadowed until its turn, one whose world changed keeping its last map meanwhile.
    private const int MaxWorldRedrawsPerFrame = 2;

    private readonly List<Item> queue = new(8);
    private readonly List<Caster> casters = new(32);
    private readonly List<LightParamData> prepared = new(8);
    private readonly List<Matrix4x4> volumes = new(8);
    private readonly List<Item> preparedItems = new(8);
    private long preparedKey = -1;
    private Matrix4x4 preparedView;
    private Matrix4x4 preparedViewProj;

    private sealed class ShadowAtlas
    {
        public ID3D11Texture2D* Texture;
        public ID3D11DepthStencilView* Dsv;
        public ID3D11ShaderResourceView* Srv;

        public void Release()
        {
            ComPtrUtil.Release(ref Dsv);
            ComPtrUtil.Release(ref Srv);
            ComPtrUtil.Release(ref Texture);
        }
    }

    // One shadowed light's maps, the constants its faces are drawn and read with, and what its world map was drawn from.
    private sealed class LightShadow
    {
        public ShadowAtlas? World;
        public ShadowAtlas? Frame;
        public bool WorldValid;
        public int WorldHash;

        // What the world map was last drawn from, to name what changed when it is redrawn: the light and each object in
        // reach with its transform and whether its model was loaded.
        public Vector3 DrawnPosition;
        public float DrawnRange;
        public readonly List<(string Path, Matrix4x4 World, bool Ready)> Drawn = new();
        public bool FrameValid;

        // Whether a character or a Draw3D caster stands within the light's reach this frame: without one, the mask reads
        // the world map as it is and the frame map is neither copied nor drawn into.
        public bool DynamicCharacters;

        // The faces a character's sphere falls in: a character is re-issued only into those.
        public int CharacterFaces;
        public bool DynamicObjects;

        // The frame the face constants were last filled for.
        public long ReadyKey = -1;

        public ShadowAtlas? MapFor(long frameKey) => ReadyKey != frameKey ? null : FrameValid ? Frame : WorldValid ? World : null;
        public readonly Matrix4x4[] WorldToClip = new Matrix4x4[OmniShadowLayout.Faces];
        public readonly GpuBuffer?[] FaceCameras = new GpuBuffer?[OmniShadowLayout.Faces];
        public GpuBuffer? OmniParam;

        public void Release()
        {
            World?.Release();
            Frame?.Release();
            World = Frame = null;
            for (var i = 0; i < FaceCameras.Length; i++)
            {
                FaceCameras[i]?.Dispose();
                FaceCameras[i] = null;
            }

            OmniParam?.Dispose();
            OmniParam = null;
        }
    }

    // Per light index.
    private readonly List<LightShadow?> shadows = new();

    // The layout the maps were made for, the frame they were begun for, and the frame Draw3D's casters went into them.
    private OmniShadowLayout? shadowLayout;
    private long shadowFrameKey = -1;
    private long castersKey = -1;
    private bool statesReversed;

    private readonly StateGuard guard = new();
    private readonly StateGuard shadowGuard = new();
    private GpuBuffer? frameCb;
    private GpuBuffer? objectCb;
    private GpuBuffer? lightCb;
    private GpuBuffer? drawParamCb;
    private GpuBuffer? biasCb;
    private GpuBuffer? depthCb;
    private Mesh? sphere;
    private ID3D11RasterizerState* backFaces;
    private ID3D11RasterizerState* casterRaster;
    private ID3D11DepthStencilState* noDepth;
    private ID3D11DepthStencilState* casterDepth;
    private readonly Dictionary<(nint Resource, DXGI_FORMAT Format), nint> rtvs = new();
    private nint depthSrvResource;
    private ID3D11ShaderResourceView* depthSrv;

    // The screen shadow mask, one light at a time.
    private ID3D11Texture2D* mask;
    private ID3D11RenderTargetView* maskRtv;
    private ID3D11ShaderResourceView* maskSrv;
    private uint maskWidth;
    private uint maskHeight;

    // The game's background objects near the shadowed lights.
    public GameShadowWorld? World { get; set; }

    public bool HasLights => queue.Count > 0;

    public int Count => queue.Count;

    public bool HasShadowedLights
    {
        get
        {
            foreach (var light in queue)
            {
                if (light.CastShadows)
                    return true;
            }

            return false;
        }
    }

    // Lights drawn into the game's frame the last time it ran, and how many of them with a shadow.
    public int LastDrawnIntoGame { get; private set; }

    public int LastShadowedIntoGame { get; private set; }

    // What casts the lights' shadows once the frame's rule ran, and each light's distance from the viewer the rule ranked
    // from to the cube it reaches, for the report. Present time, refreshed every SummaryFrames frames.
    public string ShadowSummary { get; private set; } = "none yet";

    private const int SummaryLights = 6;
    private const int SummaryFrames = 30;
    private int summaryAge = SummaryFrames;

    public void NoteShadows(Vector3? viewer)
    {
        if (++summaryAge < SummaryFrames)
            return;

        summaryAge = 0;
        int world = 0, characters = 0, objects = 0;
        foreach (var light in queue)
        {
            world += light.Casts(LightShadowCasters.World) ? 1 : 0;
            characters += light.Casts(LightShadowCasters.Characters) ? 1 : 0;
            objects += light.Casts(LightShadowCasters.Objects) ? 1 : 0;
        }

        var text = new System.Text.StringBuilder($"{world} cast the world, {characters} the characters, {objects} Draw3D objects");
        if (viewer is { } at)
        {
            text.Append("; from the player:");
            for (var i = 0; i < queue.Count && i < SummaryLights; i++)
                text.Append($" {BoundsDistance(at, queue[i].Position, queue[i].Range):F1} m [{(queue[i].CastShadows ? queue[i].Casters : LightShadowCasters.None)}]");
        }

        ShadowSummary = text.ToString();
    }

    // The game's objects drawn into the world maps the last time one was redrawn, and how many world maps were redrawn
    // in the last frame.
    public int LastWorldObjects { get; private set; }

    public int LastWorldRedraws { get; private set; }

    public void Clear()
    {
        queue.Clear();
        casters.Clear();
    }

    public void Enqueue(in Item item) => queue.Add(item);

    public void EnqueueCaster(Mesh mesh, in Matrix4x4 world) => casters.Add(new Caster(mesh, world));

    // Light.RegisterWithRenderer and the shadow manager's slot pass: a lamp is a candidate when its brightest channel
    // times its intensity exceeds 0.3; candidates are ranked by their distance from the player to the light's bounds,
    // negative inside; past 200 m or 20 slots nothing keeps a shadow; characters cast only within 75 m (the manager's
    // constant), for the first ShadowLightValidType lamps that ask for them.
    internal const float GameShadowBrightness = 0.3f;
    internal const float GameShadowDistance = 200f;
    internal const int GameShadowSlots = 20;
    internal const float GameCharacterShadowDistance = 75f;

    public void ApplyGameShadowRule(Vector3 viewer, int characterLamps) => SelectLikeTheGame(queue, viewer, characterLamps);

    private static readonly List<(float Score, int Index)> RankScratch = new(8);

    internal static void SelectLikeTheGame(List<Item> lights, Vector3 viewer, int characterLamps)
    {
        var ranked = RankScratch;
        ranked.Clear();
        for (var i = 0; i < lights.Count; i++)
        {
            var light = lights[i];
            if (!light.CastShadows)
                continue;

            var brightest = MathF.Max(light.Color.X, MathF.Max(light.Color.Y, light.Color.Z));
            if (brightest * light.Intensity > GameShadowBrightness)
                ranked.Add((BoundsDistance(viewer, light.Position, light.Range), i));
            else
                lights[i] = light with { CastShadows = false };
        }

        ranked.Sort(static (a, b) => a.Score.CompareTo(b.Score));
        var characters = 0;
        for (var rank = 0; rank < ranked.Count; rank++)
        {
            var (score, index) = ranked[rank];
            var light = lights[index];
            if (rank >= GameShadowSlots || score > GameShadowDistance)
            {
                lights[index] = light with { CastShadows = false };
                continue;
            }

            if ((light.Casters & LightShadowCasters.Characters) == 0)
                continue;

            if (score < GameCharacterShadowDistance && characters < characterLamps)
            {
                characters++;
                continue;
            }

            var casters = light.Casters & ~LightShadowCasters.Characters;
            lights[index] = light with { Casters = casters, CastShadows = casters != LightShadowCasters.None };
        }

        ranked.Clear();
    }

    // The distance from a point to the cube a light reaches, minus the distance to the nearest face when inside.
    internal static float BoundsDistance(Vector3 point, Vector3 centre, float range)
    {
        var d = Vector3.Abs(point - centre) - new Vector3(range);
        var outside = Vector3.Max(d, Vector3.Zero).Length();
        return outside > 0f ? outside : MathF.Max(d.X, MathF.Max(d.Y, d.Z));
    }

    // The shadowed lights, centre and range in w.
    public void CollectShadowedSpheres(List<Vector4> into)
    {
        into.Clear();
        foreach (var light in queue)
        {
            if (light.CastShadows)
                into.Add(new Vector4(light.Position, light.Range));
        }
    }

    // Once per frame, by whichever draw comes first: the constants in the view space the light shader rebuilds its
    // pixels in, and each volume's world matrix.
    public void Prepare(in Matrix4x4 view, in Matrix4x4 viewProj, long frameKey)
    {
        if (frameKey == preparedKey)
            return;

        preparedKey = frameKey;
        preparedView = view;
        preparedViewProj = viewProj;
        prepared.Clear();
        volumes.Clear();
        preparedItems.Clear();
        foreach (var light in queue)
        {
            prepared.Add(Fill(in light, in view));
            volumes.Add(Matrix4x4.CreateScale(light.Range * VolumeScale) * Matrix4x4.CreateTranslation(light.Position));
            preparedItems.Add(light);
        }
    }

    // m_Position in view space, the diffuse and specular colours, m_Attenuation (z = 1 / range squared, w = intensity:
    // the shader takes w / d^2 times its attenuation table at (d / range)^2), an open clip box, the view-to-light matrix
    // the mask shader finds a direction's map face with (axes of the world, origin at the light), and fades of zero: the
    // shadow at full strength.
    internal static LightParamData Fill(in Item light, in Matrix4x4 view)
    {
        var data = default(LightParamData);
        var p = data.Values;
        var viewPosition = Vector3.Transform(light.Position, view);
        p[Position] = viewPosition.X;
        p[Position + 1] = viewPosition.Y;
        p[Position + 2] = viewPosition.Z;
        p[DiffuseColor] = light.Color.X;
        p[DiffuseColor + 1] = light.Color.Y;
        p[DiffuseColor + 2] = light.Color.Z;
        p[SpecularColor] = light.Color.X * light.Specular;
        p[SpecularColor + 1] = light.Color.Y * light.Specular;
        p[SpecularColor + 2] = light.Color.Z * light.Specular;
        p[Attenuation + 2] = 1f / (light.Range * light.Range);
        p[Attenuation + 3] = light.Intensity;
        for (var i = 0; i < 3; i++)
        {
            p[ClipMin + i] = -OpenClip;
            p[ClipMax + i] = OpenClip;
        }

        Matrix4x4.Invert(view, out var inverseView);
        Write(p, WorldViewInverse, inverseView * Matrix4x4.CreateTranslation(-light.Position), 3);
        p[FadeStatic] = 0f;
        p[FadeDynamic] = 0f;
        return data;
    }

    // In the game's frame, its first lit composite draw about to run: into the two textures that draw reads its light
    // from, with the inputs it has bound and the scene depth. bg_composite binds t1 occlusion, t2 the shader-type
    // buffer, t3 and t4 the diffuse and specular light, t5 to t9 G-buffer targets 0 to 4.
    public void DrawIntoGame(RenderDevice device, ShaderLibrary shaders, GameDrawCapture capture)
    {
        LastDrawnIntoGame = 0;
        LastShadowedIntoGame = 0;
        if (prepared.Count == 0)
            return;

        var ctx = device.Context;
        var bound = stackalloc ID3D11ShaderResourceView*[GameDrawCapture.MaxResources];
        var samplers = stackalloc ID3D11SamplerState*[GameDrawCapture.MaxResources];
        var cbs = stackalloc ID3D11Buffer*[2];
        ctx->PSGetShaderResources(0, GameDrawCapture.MaxResources, bound);
        ctx->PSGetSamplers(0, GameDrawCapture.MaxResources, samplers);
        ctx->PSGetConstantBuffers(0, 2, cbs);
        var viewportCount = 1u;
        D3D11_VIEWPORT viewport;
        ctx->RSGetViewports(&viewportCount, &viewport);

        guard.Capture(ctx);
        try
        {
            var diffuse = RtvFor(device, bound[3]);
            var specular = RtvFor(device, bound[4]);
            var depth = DepthSrv(device, capture.GBufferDepth);
            if (diffuse == null || specular == null || depth == null || viewportCount == 0 || bound[3] == null)
                return;

            D3D11_TEXTURE2D_DESC lightDesc;
            ((ID3D11Texture2D*)GameDrawCapture.ResourceOf(bound[3]))->GetDesc(&lightDesc);
            var inputs = new LightInputs
            {
                Depth = (nint)depth,
                Occlusion = (nint)bound[1],
                TypeBuffer = (nint)bound[2],
                GBuffer0 = (nint)bound[5],
                GBuffer1 = (nint)bound[6],
                GBuffer2 = (nint)bound[7],
                GBuffer3 = (nint)bound[8],
                GBuffer4 = (nint)bound[9],
                Common = (nint)cbs[0],
                Camera = (nint)cbs[1],
                Viewport = viewport,
                Width = lightDesc.Width,
                Height = lightDesc.Height,
            };

            NoteCostFrame(preparedKey);
            var started = Stopwatch.GetTimestamp();
            lightsGpu.Begin(device.Device, ctx);
            LastDrawnIntoGame = DrawAll(device, shaders, ctx, capture, diffuse, specular, in inputs, inGameFrame: true, out var shadowed);
            lightsGpu.End(ctx);
            costLights += Stopwatch.GetTimestamp() - started;
            LastShadowedIntoGame = shadowed;
        }
        finally
        {
            guard.Restore(ctx);

            // Past the guard's slots: the composite's own inputs and samplers, as it bound them.
            ctx->PSSetShaderResources(0, GameDrawCapture.MaxResources, bound);
            ctx->PSSetSamplers(0, GameDrawCapture.MaxResources, samplers);
            for (var i = 0; i < GameDrawCapture.MaxResources; i++)
            {
                if (bound[i] != null)
                    bound[i]->Release();
                if (samplers[i] != null)
                    samplers[i]->Release();
            }

            for (var i = 0; i < 2; i++)
            {
                if (cbs[i] != null)
                    cbs[i]->Release();
            }
        }
    }

    // Every prepared light, on any context, into the two light textures. A shadowed light has the game's mask shader
    // render its mask, then draws with the masked variant; an unshadowed one with the plain variant, or with the masked
    // one over a mask left lit. In the game's frame the shadow maps are begun if the G-buffer pass did not, and take
    // Draw3D's casters; the replay reads them as the frame left them. Returns how many were drawn. The caller restores
    // the state.
    public int DrawAll(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx, GameDrawCapture capture,
        ID3D11RenderTargetView* diffuse, ID3D11RenderTargetView* specular, in LightInputs inputs, bool inGameFrame, out int shadowed)
    {
        shadowed = 0;
        if (prepared.Count == 0 || inputs.Common == 0 || inputs.Camera == 0 || !EnsureResources(device)
            || shaders.GetLightVolume(device) is not { } volume || sphere is not { } mesh || mesh.Vb == null || mesh.Ib == null)
            return 0;

        var plain = capture.PointLightTemplate;
        var masked = capture.MaskedPointLightTemplate;
        var hasMask = masked != null && EnsureMask(device, inputs.Width, inputs.Height);
        var maskTemplate = capture.ShadowMaskTemplate;
        var layout = capture.OmniLayout;
        var canShadow = hasMask && maskTemplate != null && layout != null && (inGameFrame || layout == shadowLayout);
        if (canShadow && inGameFrame)
        {
            if (shadowFrameKey != preparedKey)
                BeginShadowFrameCore(device, shaders, ctx, layout!, in preparedView, preparedKey);
            DrawCasters(device, shaders, ctx);
        }

        var drawn = 0;
        var lit = stackalloc float[4] { 1f, 1f, 1f, 1f };
        for (var i = 0; i < prepared.Count; i++)
        {
            var shadow = canShadow && preparedItems[i].CastShadows && i < shadows.Count ? shadows[i] : null;
            if (shadow?.MapFor(shadowFrameKey) is { } frameMap && shadow.OmniParam is { } omni)
            {
                DrawMask(ctx, volume, mesh, maskTemplate!, i, frameMap, omni, capture.ShadowBias, in inputs);
                DrawLight(ctx, volume, mesh, masked!, i, diffuse, specular, in inputs);
                shadowed++;
            }
            else if (plain != null)
            {
                DrawLight(ctx, volume, mesh, plain, i, diffuse, specular, in inputs);
            }
            else if (hasMask)
            {
                ctx->ClearRenderTargetView(maskRtv, lit);
                DrawLight(ctx, volume, mesh, masked!, i, diffuse, specular, in inputs);
            }
            else
            {
                continue;
            }

            drawn++;
        }

        var nullTargets = stackalloc ID3D11RenderTargetView*[2];
        ctx->OMSetRenderTargets(2, nullTargets, null);
        return drawn;
    }

    public bool ShadowFrameBegun(long frameKey) => shadowFrameKey == frameKey;

    // The frame's first G-buffer draw: each shadowed light's face constants for this view, its world map redrawn if
    // anything in it changed, and its frame map started from a copy of it. The game's state is kept.
    public void BeginShadowFrame(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx, OmniShadowLayout layout, in Matrix4x4 view, long frameKey)
    {
        if (!EnsureResources(device))
            return;

        shadowGuard.Capture(ctx);
        try
        {
            BeginShadowFrameCore(device, shaders, ctx, layout, in view, frameKey);
        }
        finally
        {
            shadowGuard.Restore(ctx);
        }
    }

    private void BeginShadowFrameCore(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx, OmniShadowLayout layout, in Matrix4x4 view, long frameKey)
    {
        NoteCostFrame(frameKey);
        var started = Stopwatch.GetTimestamp();
        shadowBeginGpu.Begin(device.Device, ctx);
        try
        {
            BeginShadowFrameWork(device, shaders, ctx, layout, in view, frameKey);
        }
        finally
        {
            shadowBeginGpu.End(ctx);
            costShadowBegin += Stopwatch.GetTimestamp() - started;
        }
    }

    private void BeginShadowFrameWork(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx, OmniShadowLayout layout, in Matrix4x4 view, long frameKey)
    {
        shadowFrameKey = frameKey;
        LastWorldRedraws = 0;
        if (layout != shadowLayout)
        {
            foreach (var shadow in shadows)
                shadow?.Release();
            shadows.Clear();
            shadowLayout = layout;
        }

        if (!EnsureShadowStates(device, layout.ReversedDepth))
            return;

        World?.BeginFrame();
        var placements = World?.Placements ?? [];
        Matrix4x4.Invert(view, out var inverseView);
        for (var i = 0; i < queue.Count; i++)
        {
            var light = queue[i];
            if (i < shadows.Count && shadows[i] is { } idle)
                idle.FrameValid = idle.DynamicCharacters = idle.DynamicObjects = false;
            if (!light.CastShadows || EnsureShadow(device, ctx, i, layout) is not { } shadow)
                continue;

            for (var face = 0; face < OmniShadowLayout.Faces; face++)
            {
                shadow.WorldToClip[face] = Matrix4x4.CreateTranslation(-light.Position) * layout.LightToClip(face, ShadowNear, light.Range);
                var camera = default(CameraParameterData);
                FillCamera(camera.Values, in view, inverseView * shadow.WorldToClip[face]);
                shadow.FaceCameras[face]!.UpdateConstant(ctx, in camera);
            }

            var omni = default(OmniShadowParamData);
            FillOmni(omni.Values, layout, shadow.WorldToClip, in inverseView);
            shadow.OmniParam!.UpdateConstant(ctx, in omni);
            shadow.ReadyKey = frameKey;

            var hash = WorldHash(device, in light, placements, layout);
            if ((!shadow.WorldValid || hash != shadow.WorldHash) && LastWorldRedraws < MaxWorldRedrawsPerFrame)
            {
                if (shadow.WorldValid)
                    LastRedrawReason = RedrawReason(device, shadow, in light, placements);
                DrawWorld(device, shaders, ctx, shadow, in light, placements, layout);
                NoteDrawn(device, shadow, in light, placements);
                shadow.WorldHash = hash;
                shadow.WorldValid = true;
                LastWorldRedraws++;
            }

            shadow.CharacterFaces = light.Casts(LightShadowCasters.Characters) ? CharacterFaces(in light, shadow.WorldToClip) : 0;
            shadow.DynamicCharacters = shadow.CharacterFaces != 0;
            shadow.DynamicObjects = light.Casts(LightShadowCasters.Objects) && CasterReaches(in light);
            shadow.FrameValid = false;
            if (!shadow.WorldValid || !shadow.DynamicCharacters && !shadow.DynamicObjects || (shadow.Frame ??= CreateAtlas(device, layout.AtlasSize)) == null)
                continue;

            ctx->CopyResource((ID3D11Resource*)shadow.Frame.Texture, (ID3D11Resource*)shadow.World!.Texture);
            costCopies++;
            shadow.FrameValid = true;
        }
    }

    // A G-buffer draw of a character, just issued: once more into the frame map of each light characters cast for, per
    // face, with the face's projection in the vertex shader's g_CameraParameter slot. The game's vertex shaders place a character in
    // the view space of the pass and project it with m_MainViewToProjectionMatrix, which the face's constants map from
    // that view to the face.
    public void DuplicateCharacterDraw(ID3D11DeviceContext* ctx, in GameDrawCapture.DrawArgs args, int cameraSlot)
    {
        if (cameraSlot < 0 || cameraSlot >= 14 || shadowLayout is not { } layout || casterRaster == null)
            return;

        var any = false;
        for (var i = 0; i < queue.Count && !any; i++)
            any = i < shadows.Count && shadows[i] is { FrameValid: true, DynamicCharacters: true };
        if (!any)
            return;

        var started = Stopwatch.GetTimestamp();
        var rtvsNow = stackalloc ID3D11RenderTargetView*[8];
        ID3D11DepthStencilView* dsvNow = null;
        ctx->OMGetRenderTargets(8, rtvsNow, &dsvNow);
        var viewportCount = 16u;
        var viewportsNow = stackalloc D3D11_VIEWPORT[16];
        ctx->RSGetViewports(&viewportCount, viewportsNow);
        ID3D11RasterizerState* rasterNow = null;
        ctx->RSGetState(&rasterNow);
        ID3D11DepthStencilState* depthNow = null;
        uint stencilNow;
        ctx->OMGetDepthStencilState(&depthNow, &stencilNow);
        ID3D11Buffer* cameraNow = null;
        ctx->VSGetConstantBuffers((uint)cameraSlot, 1, &cameraNow);

        try
        {
            ctx->RSSetState(casterRaster);
            ctx->OMSetDepthStencilState(casterDepth, 0);
            for (var i = 0; i < queue.Count; i++)
            {
                if (i >= shadows.Count || shadows[i] is not { FrameValid: true, DynamicCharacters: true, Frame: { } frame } shadow)
                    continue;

                ctx->OMSetRenderTargets(0, null, frame.Dsv);
                for (var face = 0; face < OmniShadowLayout.Faces; face++)
                {
                    if ((shadow.CharacterFaces & (1 << face)) == 0)
                        continue;

                    var viewport = layout.Viewport(face);
                    ctx->RSSetViewports(1, &viewport);
                    var buffer = shadow.FaceCameras[face]!.Buffer;
                    ctx->VSSetConstantBuffers((uint)cameraSlot, 1, &buffer);
                    Issue(ctx, in args);
                    costCharacterIssues++;
                }
            }
        }
        finally
        {
            ctx->VSSetConstantBuffers((uint)cameraSlot, 1, &cameraNow);
            ctx->OMSetDepthStencilState(depthNow, stencilNow);
            ctx->RSSetState(rasterNow);
            ctx->RSSetViewports(viewportCount, viewportsNow);
            ctx->OMSetRenderTargets(8, rtvsNow, dsvNow);
            for (var i = 0; i < 8; i++)
            {
                if (rtvsNow[i] != null)
                    rtvsNow[i]->Release();
            }

            if (dsvNow != null)
                dsvNow->Release();
            if (rasterNow != null)
                rasterNow->Release();
            if (depthNow != null)
                depthNow->Release();
            if (cameraNow != null)
                cameraNow->Release();
            costCharacters += Stopwatch.GetTimestamp() - started;
        }
    }

    // What the light pass cost in its last whole frame, for the report: CPU on the render thread, and the GPU time of
    // the shadow maps' frame start (world redraws and copies) and of the masks and lights.
    public string CostSummary { get; private set; } = "not measured yet";

    private readonly GpuSectionTimer shadowBeginGpu = new();
    private readonly GpuSectionTimer lightsGpu = new();
    private long costKey = -1;
    private long costShadowBegin;
    private long costCharacters;
    private long costLights;
    private int costCharacterIssues;
    private int costCopies;
    private int costAge = SummaryFrames;

    private void NoteCostFrame(long frameKey)
    {
        if (frameKey == costKey)
            return;

        costKey = frameKey;
        if (++costAge >= SummaryFrames)
        {
            costAge = 0;
            CostSummary = $"CPU {Ms(costShadowBegin):F2} ms shadow frame start, {Ms(costCharacters):F2} ms characters ({costCharacterIssues} draws re-issued), "
                          + $"{Ms(costLights):F2} ms masks and lights; GPU {shadowBeginGpu.LastMs:F2} ms shadow frame start ({costCopies} map copies), "
                          + $"{lightsGpu.LastMs:F2} ms masks and lights";
        }

        costShadowBegin = costCharacters = costLights = 0;
        costCharacterIssues = costCopies = 0;
    }

    private static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    // What the world map was drawn from: the light, the layout, and each object in reach with whether its model is loaded.
    // Asking starts the loads.
    private int WorldHash(RenderDevice device, in Item light, GameShadowWorld.Placement[] placements, OmniShadowLayout layout)
    {
        var hash = HashCode.Combine(light.Position, light.Range, layout, light.Casts(LightShadowCasters.World));
        if (!light.Casts(LightShadowCasters.World))
            return hash;

        foreach (var placement in placements)
        {
            if (!Reaches(in light, placement.Center, placement.Radius))
                continue;

            var ready = World?.MeshFor(device, placement.Path) != null;
            hash = HashCode.Combine(hash, placement.Path, placement.World, ready);
        }

        return hash;
    }

    // Spheres around the characters, centre and radius in w, set on the framework thread.
    private volatile Vector4[] characterSpheres = [];

    public void SetCharacterSpheres(Vector4[] spheres) => characterSpheres = spheres;

    private int CharacterFaces(in Item light, Matrix4x4[] worldToClip)
    {
        var faces = 0;
        foreach (var sphere in characterSpheres)
        {
            var center = new Vector3(sphere.X, sphere.Y, sphere.Z);
            if (!Reaches(in light, center, sphere.W))
                continue;

            for (var face = 0; face < OmniShadowLayout.Faces; face++)
            {
                if (SphereInFrustumSides(in worldToClip[face], center, sphere.W))
                    faces |= 1 << face;
            }
        }

        return faces;
    }

    // Whether a sphere touches the four side planes of a row-vector clip transform (w +- x, w +- y >= 0), a test that
    // may keep a sphere just outside a corner but never drops one inside.
    internal static bool SphereInFrustumSides(in Matrix4x4 m, Vector3 center, float radius)
    {
        var w = new Vector4(m.M14, m.M24, m.M34, m.M44);
        var x = new Vector4(m.M11, m.M21, m.M31, m.M41);
        var y = new Vector4(m.M12, m.M22, m.M32, m.M42);
        return Inside(w + x) && Inside(w - x) && Inside(w + y) && Inside(w - y);

        bool Inside(Vector4 plane)
        {
            var normal = new Vector3(plane.X, plane.Y, plane.Z);
            return Vector3.Dot(normal, center) + plane.W >= -radius * normal.Length();
        }
    }

    private bool CasterReaches(in Item light)
    {
        foreach (var caster in casters)
        {
            if (caster.Mesh.IsDisposed)
                continue;

            var bounds = caster.Mesh.LocalBounds.Transform(caster.World);
            if (Reaches(in light, bounds.Center, bounds.Radius))
                return true;
        }

        return false;
    }

    // Why the last world map that had already been drawn was drawn again, for the report.
    public string LastRedrawReason { get; private set; } = "none";

    private void NoteDrawn(RenderDevice device, LightShadow shadow, in Item light, GameShadowWorld.Placement[] placements)
    {
        shadow.DrawnPosition = light.Position;
        shadow.DrawnRange = light.Range;
        shadow.Drawn.Clear();
        foreach (var placement in placements)
        {
            if (Reaches(in light, placement.Center, placement.Radius))
                shadow.Drawn.Add((placement.Path, placement.World, World?.IsReady(placement.Path) == true));
        }
    }

    private string RedrawReason(RenderDevice device, LightShadow shadow, in Item light, GameShadowWorld.Placement[] placements)
    {
        if (light.Position != shadow.DrawnPosition || light.Range != shadow.DrawnRange)
            return $"the light moved by {Vector3.Distance(light.Position, shadow.DrawnPosition):F4} m or its range changed";

        var index = 0;
        foreach (var placement in placements)
        {
            if (!Reaches(in light, placement.Center, placement.Radius))
                continue;

            if (index >= shadow.Drawn.Count)
                return $"an object came into reach: {placement.Path}";

            var drawn = shadow.Drawn[index++];
            if (drawn.Path != placement.Path)
                return $"the objects in reach changed at {index - 1}: {drawn.Path} became {placement.Path}";
            if (drawn.World != placement.World)
                return $"{placement.Path} moved by {Vector3.Distance(drawn.World.Translation, placement.World.Translation):F4} m";
            if (drawn.Ready != (World?.IsReady(placement.Path) == true))
                return $"{placement.Path} finished loading";
        }

        return index < shadow.Drawn.Count ? $"{shadow.Drawn.Count - index} objects left reach" : "the layout or the light's casters changed";
    }

    private static bool Reaches(in Item light, Vector3 center, float radius)
    {
        var reach = light.Range + radius;
        return Vector3.DistanceSquared(center, light.Position) <= reach * reach;
    }

    private void DrawWorld(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx, LightShadow shadow, in Item light,
        GameShadowWorld.Placement[] placements, OmniShadowLayout layout)
    {
        var world = shadow.World!;
        ctx->ClearDepthStencilView(world.Dsv, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, layout.ClearDepth, 0);
        if (!light.Casts(LightShadowCasters.World) || World is not { } scene || !BindDepthPipeline(device, shaders, ctx))
            return;

        ctx->OMSetRenderTargets(0, null, world.Dsv);
        var objects = 0;
        foreach (var placement in placements)
        {
            if (!Reaches(in light, placement.Center, placement.Radius) || scene.MeshFor(device, placement.Path) is not { } model)
                continue;

            objects++;
            var vb = model.Vb;
            uint stride = (uint)sizeof(Vector3), offset = 0;
            ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
            ctx->IASetIndexBuffer(model.Ib, DXGI_FORMAT.DXGI_FORMAT_R32_UINT, 0);
            var toLight = placement.Center - light.Position;
            for (var face = 0; face < OmniShadowLayout.Faces; face++)
            {
                if (Vector3.Dot(toLight, layout.Axis(face)) < -placement.Radius)
                    continue;

                var viewport = layout.Viewport(face);
                ctx->RSSetViewports(1, &viewport);
                var data = new ShadowDepthCBData { WorldToClip = Matrix4x4.Transpose(placement.World * shadow.WorldToClip[face]) };
                depthCb!.UpdateConstant(ctx, in data);
                ctx->DrawIndexed(model.IndexCount, 0, 0);
            }
        }

        LastWorldObjects = objects;
    }

    // Draw3D's casters within the range of each light they cast for, into its frame map. Once per frame: the replay
    // reuses it.
    private void DrawCasters(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx)
    {
        if (castersKey == preparedKey || shadowLayout is not { } layout)
            return;

        castersKey = preparedKey;
        if (casters.Count == 0 || !BindDepthPipeline(device, shaders, ctx))
            return;

        for (var i = 0; i < queue.Count; i++)
        {
            var light = queue[i];
            if (i >= shadows.Count || shadows[i] is not { FrameValid: true, DynamicObjects: true, Frame: { } frame } shadow)
                continue;

            ctx->OMSetRenderTargets(0, null, frame.Dsv);
            foreach (var caster in casters)
            {
                if (caster.Mesh.IsDisposed || caster.Mesh.Vb == null || caster.Mesh.Ib == null)
                    continue;

                var bounds = caster.Mesh.LocalBounds.Transform(caster.World);
                if (!Reaches(in light, bounds.Center, bounds.Radius))
                    continue;

                var vb = caster.Mesh.Vb;
                uint stride = (uint)sizeof(Vertex3D), offset = 0;
                ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
                ctx->IASetIndexBuffer(caster.Mesh.Ib, caster.Mesh.IndexFormat, 0);
                for (var face = 0; face < OmniShadowLayout.Faces; face++)
                {
                    var viewport = layout.Viewport(face);
                    ctx->RSSetViewports(1, &viewport);
                    var data = new ShadowDepthCBData { WorldToClip = Matrix4x4.Transpose(caster.World * shadow.WorldToClip[face]) };
                    depthCb!.UpdateConstant(ctx, in data);
                    ctx->DrawIndexed((uint)caster.Mesh.IndexCount, 0, 0);
                }
            }
        }
    }

    // Positions only, both sides, slope-biased, no pixel shader.
    private bool BindDepthPipeline(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx)
    {
        if (shaders.GetLightShadowDepth(device) is not { } pipeline || depthCb == null)
            return false;

        ctx->RSSetState(casterRaster);
        ctx->OMSetDepthStencilState(casterDepth, 0);
        var blendFactor = stackalloc float[4];
        ctx->OMSetBlendState(null, blendFactor, 0xFFFFFFFF);
        ctx->IASetInputLayout(pipeline.Layout);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(pipeline.Vs, null, 0);
        ctx->GSSetShader(null, null, 0);
        ctx->PSSetShader(null, null, 0);
        var buffer = depthCb.Buffer;
        ctx->VSSetConstantBuffers(0, 1, &buffer);
        return true;
    }

    // g_OmniShadowParam for one light: both maps read from the same atlas, each face from view space straight to it.
    internal static void FillOmni(float* p, OmniShadowLayout layout, Matrix4x4[] worldToClip, in Matrix4x4 inverseView)
    {
        float size = layout.AtlasSize;
        for (var map = 0; map < OmniMaps; map++)
        {
            var at = map * GameDrawCapture.OmniShadowMapFloats;
            for (var face = 0; face < OmniShadowLayout.Faces; face++)
                Write(p, at + (face * 16), inverseView * worldToClip[face] * OmniShadowLayout.ClipToAtlas(face), 4);

            p[at + 64] = size;
            p[at + 65] = size;
            p[at + 66] = 1f / size;
            p[at + 67] = 1f / size;
            for (var face = 0; face < OmniShadowLayout.Faces; face++)
            {
                var rectangle = layout.AtlasRectangle(face);
                var r = at + GameDrawCapture.OmniShadowRectangles + (face * 4);
                p[r] = rectangle.X;
                p[r + 1] = rectangle.Y;
                p[r + 2] = rectangle.Z;
                p[r + 3] = rectangle.W;
            }
        }
    }

    // g_CameraParameter for a view and a projection from it, in Draw3D's row-vector convention. The game's matrices are
    // row_major and applied to column vectors: each is stored transposed; the 3x4 ones keep their first three rows.
    internal static void FillCamera(float* p, in Matrix4x4 view, in Matrix4x4 proj)
    {
        Matrix4x4.Invert(view, out var inverseView);
        var viewProj = view * proj;
        Matrix4x4.Invert(viewProj, out var inverseViewProj);
        Matrix4x4.Invert(proj, out var inverseProj);

        Write(p, 0, in view, 3);
        Write(p, 12, in inverseView, 3);
        Write(p, 24, in viewProj, 4);
        Write(p, 40, in inverseViewProj, 4);
        Write(p, 56, in inverseProj, 4);
        Write(p, 72, in proj, 4);
        Write(p, 88, in proj, 4);
        Write(p, 104, in view, 3);
        Write(p, 116, in inverseView, 3);
        Write(p, 128, in viewProj, 4);
        Write(p, 144, in inverseViewProj, 4);
        Write(p, 160, in proj, 4);
        Write(p, 176, in inverseProj, 4);
        Write(p, 192, Matrix4x4.Identity, 4);
        Write(p, 208, Matrix4x4.Identity, 3);
        Write(p, 220, in inverseView, 3);
    }

    // Row r of the transposed matrix: column r of the row-vector one.
    private static void Write(float* p, int offset, in Matrix4x4 m, int rows)
    {
        for (var r = 0; r < rows; r++)
        {
            p[offset + r * 4] = m[0, r];
            p[offset + r * 4 + 1] = m[1, r];
            p[offset + r * 4 + 2] = m[2, r];
            p[offset + r * 4 + 3] = m[3, r];
        }
    }

    private static void Issue(ID3D11DeviceContext* ctx, in GameDrawCapture.DrawArgs args)
    {
        switch (args.Kind)
        {
            case GameDrawCapture.DrawKind.Draw:
                ctx->Draw(args.Count, args.Start);
                break;
            case GameDrawCapture.DrawKind.DrawIndexed:
                ctx->DrawIndexed(args.Count, args.Start, args.BaseVertex);
                break;
            case GameDrawCapture.DrawKind.DrawInstanced:
                ctx->DrawInstanced(args.Count, args.Instances, args.Start, args.StartInstance);
                break;
            case GameDrawCapture.DrawKind.DrawIndexedInstanced:
                ctx->DrawIndexedInstanced(args.Count, args.Instances, args.Start, args.BaseVertex, args.StartInstance);
                break;
        }
    }

    // The game's mask shader over the light's volume, into the mask cleared lit: its inputs in the slots it read them
    // from, the light's frame map for each shadow map and the game's own index table.
    private void DrawMask(ID3D11DeviceContext* ctx, ShaderPipeline volume, Mesh mesh, GameDrawCapture.LightTemplate template, int index,
        ShadowAtlas map, GpuBuffer omni, Vector4 bias, in LightInputs inputs)
    {
        var lit = stackalloc float[4] { 1f, 1f, 1f, 1f };
        ctx->ClearRenderTargetView(maskRtv, lit);
        var target = maskRtv;
        ctx->OMSetRenderTargets(1, &target, null);
        BindLightDraw(ctx, volume, mesh, template, index, in inputs);

        biasCb!.UpdateConstant(ctx, in bias);
        var psCbs = stackalloc ID3D11Buffer*[6]
        {
            (ID3D11Buffer*)inputs.Common, (ID3D11Buffer*)inputs.Camera, lightCb!.Buffer, drawParamCb!.Buffer, biasCb.Buffer, omni.Buffer,
        };
        ctx->PSSetConstantBuffers(0, 6, psCbs);
        BindInputs(ctx, template, in inputs, map.Srv);
        ctx->DrawIndexed((uint)mesh.IndexCount, 0, 0);

        var nullSrvs = stackalloc ID3D11ShaderResourceView*[GameDrawCapture.MaxResources];
        ctx->PSSetShaderResources(0, GameDrawCapture.MaxResources, nullSrvs);
    }

    private void DrawLight(ID3D11DeviceContext* ctx, ShaderPipeline volume, Mesh mesh, GameDrawCapture.LightTemplate template, int index,
        ID3D11RenderTargetView* diffuse, ID3D11RenderTargetView* specular, in LightInputs inputs)
    {
        var targets = stackalloc ID3D11RenderTargetView*[2] { diffuse, specular };
        ctx->OMSetRenderTargets(2, targets, null);
        BindLightDraw(ctx, volume, mesh, template, index, in inputs);

        var psCbs = stackalloc ID3D11Buffer*[4] { (ID3D11Buffer*)inputs.Common, (ID3D11Buffer*)inputs.Camera, lightCb!.Buffer, drawParamCb!.Buffer };
        ctx->PSSetConstantBuffers(0, 4, psCbs);
        BindInputs(ctx, template, in inputs, null);
        ctx->DrawIndexed((uint)mesh.IndexCount, 0, 0);
    }

    // The light's volume, the template's shader and blend, and the light's constants.
    private void BindLightDraw(ID3D11DeviceContext* ctx, ShaderPipeline volume, Mesh mesh, GameDrawCapture.LightTemplate template, int index, in LightInputs inputs)
    {
        var vp = inputs.Viewport;
        ctx->RSSetViewports(1, &vp);
        ctx->RSSetState(backFaces);
        ctx->OMSetDepthStencilState(noDepth, 0);
        var blendFactor = stackalloc float[4];
        ctx->OMSetBlendState(template.Blend, blendFactor, 0xFFFFFFFF);
        BindVolume(ctx, volume, mesh);
        ctx->PSSetShader(template.Ps, null, 0);

        var frame = default(FrameCBData);
        frame.ViewProj = Matrix4x4.Transpose(preparedViewProj);
        frameCb!.UpdateConstant(ctx, in frame);
        var vsCbs = stackalloc ID3D11Buffer*[2] { frameCb.Buffer, objectCb!.Buffer };
        ctx->VSSetConstantBuffers(0, 2, vsCbs);
        var obj = default(ObjectCBData);
        obj.World = Matrix4x4.Transpose(volumes[index]);
        objectCb.UpdateConstant(ctx, in obj);

        var light = prepared[index];
        lightCb!.UpdateConstant(ctx, in light);
        drawParamCb!.UpdateConstant(ctx, Vector4.Zero);
    }

    private void BindInputs(ID3D11DeviceContext* ctx, GameDrawCapture.LightTemplate template, in LightInputs inputs, ID3D11ShaderResourceView* shadowMap)
    {
        var srvs = stackalloc ID3D11ShaderResourceView*[GameDrawCapture.MaxResources];
        var samplers = stackalloc ID3D11SamplerState*[GameDrawCapture.MaxResources];
        for (var slot = 0; slot < GameDrawCapture.MaxResources; slot++)
        {
            srvs[slot] = (ID3D11ShaderResourceView*)(template.Inputs[slot] switch
            {
                GameDrawCapture.LightInput.Depth => inputs.Depth,
                GameDrawCapture.LightInput.Occlusion => inputs.Occlusion,
                GameDrawCapture.LightInput.TypeBuffer => inputs.TypeBuffer,
                GameDrawCapture.LightInput.GBuffer => inputs.GBuffer(template.GBufferIndex[slot]),
                GameDrawCapture.LightInput.Static or GameDrawCapture.LightInput.IndexTable => template.StaticSrvs[slot],
                GameDrawCapture.LightInput.ShadowMask => (nint)maskSrv,
                GameDrawCapture.LightInput.OmniShadow => (nint)shadowMap,
                _ => 0,
            });
            samplers[slot] = (ID3D11SamplerState*)template.Samplers[slot];
        }

        ctx->PSSetShaderResources(0, GameDrawCapture.MaxResources, srvs);
        ctx->PSSetSamplers(0, GameDrawCapture.MaxResources, samplers);
    }

    private static void BindVolume(ID3D11DeviceContext* ctx, ShaderPipeline pipeline, Mesh mesh)
    {
        ctx->IASetInputLayout(pipeline.Layout);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        var vb = mesh.Vb;
        uint stride = (uint)sizeof(Vertex3D), offset = 0;
        ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
        ctx->IASetIndexBuffer(mesh.Ib, mesh.IndexFormat, 0);
        ctx->VSSetShader(pipeline.Vs, null, 0);
        ctx->GSSetShader(null, null, 0);
    }

    private LightShadow? EnsureShadow(RenderDevice device, ID3D11DeviceContext* ctx, int index, OmniShadowLayout layout)
    {
        while (shadows.Count <= index)
            shadows.Add(null);

        if (shadows[index] is { } existing)
            return existing;

        var shadow = new LightShadow
        {
            World = CreateAtlas(device, layout.AtlasSize),
            OmniParam = GpuBuffer.CreateConstant(device, (uint)sizeof(OmniShadowParamData)),
        };

        for (var face = 0; face < OmniShadowLayout.Faces; face++)
            shadow.FaceCameras[face] = GpuBuffer.CreateConstant(device, (uint)sizeof(CameraParameterData));

        if (shadow.World == null || shadow.OmniParam == null || Array.IndexOf(shadow.FaceCameras, null) >= 0)
        {
            shadow.Release();
            return null;
        }

        shadows[index] = shadow;
        return shadow;
    }

    private static ShadowAtlas? CreateAtlas(RenderDevice device, int size)
    {
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)size,
            Height = (uint)size,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R32_TYPELESS,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
        };

        var atlas = new ShadowAtlas();
        ID3D11Texture2D* texture = null;
        if (device.Device->CreateTexture2D(&desc, null, &texture) < 0 || texture == null)
            return null;

        atlas.Texture = texture;
        var dsvDesc = new D3D11_DEPTH_STENCIL_VIEW_DESC { Format = DXGI_FORMAT.DXGI_FORMAT_D32_FLOAT, ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D };
        ID3D11DepthStencilView* dsv = null;
        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT, ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D };
        srvDesc.Texture2D.MipLevels = 1;
        ID3D11ShaderResourceView* srv = null;
        var created = device.Device->CreateDepthStencilView((ID3D11Resource*)texture, &dsvDesc, &dsv) >= 0
                      && device.Device->CreateShaderResourceView((ID3D11Resource*)texture, &srvDesc, &srv) >= 0;
        atlas.Dsv = dsv;
        atlas.Srv = srv;
        if (!created)
        {
            atlas.Release();
            return null;
        }

        return atlas;
    }

    private bool EnsureMask(RenderDevice device, uint width, uint height)
    {
        if (width == 0 || height == 0)
            return false;
        if (mask != null && maskWidth == width && maskHeight == height)
            return true;

        ComPtrUtil.Release(ref maskRtv);
        ComPtrUtil.Release(ref maskSrv);
        ComPtrUtil.Release(ref mask);
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE),
        };

        fixed (ID3D11Texture2D** p = &mask)
        {
            if (device.Device->CreateTexture2D(&desc, null, p) < 0)
                return false;
        }

        fixed (ID3D11RenderTargetView** p = &maskRtv)
        {
            if (device.Device->CreateRenderTargetView((ID3D11Resource*)mask, null, p) < 0)
                return false;
        }

        fixed (ID3D11ShaderResourceView** p = &maskSrv)
        {
            if (device.Device->CreateShaderResourceView((ID3D11Resource*)mask, null, p) < 0)
                return false;
        }

        maskWidth = width;
        maskHeight = height;
        return true;
    }

    private ID3D11RenderTargetView* RtvFor(RenderDevice device, ID3D11ShaderResourceView* like)
    {
        if (like == null)
            return null;

        var resource = GameDrawCapture.ResourceOf(like);
        D3D11_SHADER_RESOURCE_VIEW_DESC srvDesc;
        like->GetDesc(&srvDesc);
        if (rtvs.TryGetValue((resource, srvDesc.Format), out var cached))
            return (ID3D11RenderTargetView*)cached;

        var desc = new D3D11_RENDER_TARGET_VIEW_DESC { Format = srvDesc.Format, ViewDimension = D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D };
        ID3D11RenderTargetView* created = null;
        if (device.Device->CreateRenderTargetView((ID3D11Resource*)resource, &desc, &created) < 0 || created == null)
            return null;

        rtvs[(resource, srvDesc.Format)] = (nint)created;
        return created;
    }

    // The scene depth through the view its depth channel reads as.
    private ID3D11ShaderResourceView* DepthSrv(RenderDevice device, in GameDrawCapture.TargetInfo sceneDepth)
    {
        if (sceneDepth.Resource == 0)
            return null;
        if (depthSrv != null && depthSrvResource == sceneDepth.Resource)
            return depthSrv;

        ComPtrUtil.Release(ref depthSrv);
        D3D11_TEXTURE2D_DESC texDesc;
        ((ID3D11Texture2D*)sceneDepth.Resource)->GetDesc(&texDesc);
        var format = ReadableDepth(texDesc.Format);
        if (format == DXGI_FORMAT.DXGI_FORMAT_UNKNOWN)
            return null;

        var desc = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = format, ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D };
        desc.Texture2D.MipLevels = 1;
        fixed (ID3D11ShaderResourceView** p = &depthSrv)
        {
            if (device.Device->CreateShaderResourceView((ID3D11Resource*)sceneDepth.Resource, &desc, p) < 0)
                return null;
        }

        depthSrvResource = sceneDepth.Resource;
        return depthSrv;
    }

    internal static DXGI_FORMAT ReadableDepth(DXGI_FORMAT format) => format switch
    {
        DXGI_FORMAT.DXGI_FORMAT_R24G8_TYPELESS or DXGI_FORMAT.DXGI_FORMAT_D24_UNORM_S8_UINT => DXGI_FORMAT.DXGI_FORMAT_R24_UNORM_X8_TYPELESS,
        DXGI_FORMAT.DXGI_FORMAT_R32G8X24_TYPELESS or DXGI_FORMAT.DXGI_FORMAT_D32_FLOAT_S8X24_UINT => DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS,
        DXGI_FORMAT.DXGI_FORMAT_R32_TYPELESS or DXGI_FORMAT.DXGI_FORMAT_D32_FLOAT => DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT,
        DXGI_FORMAT.DXGI_FORMAT_R16_TYPELESS or DXGI_FORMAT.DXGI_FORMAT_D16_UNORM => DXGI_FORMAT.DXGI_FORMAT_R16_UNORM,
        _ => DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
    };

    private bool EnsureResources(RenderDevice device)
    {
        if (backFaces != null)
            return true;

        frameCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(FrameCBData));
        objectCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(ObjectCBData));
        lightCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(LightParamData));
        drawParamCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(Vector4));
        biasCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(Vector4));
        depthCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(ShadowDepthCBData));
        sphere ??= new Mesh(MeshBuilder.Sphere(1f, 24, 16), name: "Draw3D light volume");
        if (frameCb == null || objectCb == null || lightCb == null || drawParamCb == null || biasCb == null || depthCb == null)
            return false;

        var depthDesc = default(D3D11_DEPTH_STENCIL_DESC);
        fixed (ID3D11DepthStencilState** p = &noDepth)
        {
            if (device.Device->CreateDepthStencilState(&depthDesc, p) < 0)
                return false;
        }

        // Back faces, so a camera inside the range still covers it; unclipped by depth.
        var rasterDesc = default(D3D11_RASTERIZER_DESC);
        rasterDesc.FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID;
        rasterDesc.CullMode = D3D11_CULL_MODE.D3D11_CULL_FRONT;
        rasterDesc.DepthClipEnable = 0;
        fixed (ID3D11RasterizerState** p = &backFaces)
        {
            if (device.Device->CreateRasterizerState(&rasterDesc, p) < 0)
                return false;
        }

        return true;
    }

    // Casters from both sides, slope-biased away from the light, nearest kept: in the direction the layout's depth runs.
    private bool EnsureShadowStates(RenderDevice device, bool reversed)
    {
        if (casterRaster != null && statesReversed == reversed)
            return true;

        ComPtrUtil.Release(ref casterRaster);
        ComPtrUtil.Release(ref casterDepth);
        statesReversed = reversed;

        var casterDesc = default(D3D11_RASTERIZER_DESC);
        casterDesc.FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID;
        casterDesc.CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE;
        casterDesc.DepthClipEnable = 1;
        casterDesc.SlopeScaledDepthBias = reversed ? -ShadowSlopeBias : ShadowSlopeBias;
        fixed (ID3D11RasterizerState** p = &casterRaster)
        {
            if (device.Device->CreateRasterizerState(&casterDesc, p) < 0)
                return false;
        }

        var casterDepthDesc = default(D3D11_DEPTH_STENCIL_DESC);
        casterDepthDesc.DepthEnable = 1;
        casterDepthDesc.DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL;
        casterDepthDesc.DepthFunc = reversed ? D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER : D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS;
        fixed (ID3D11DepthStencilState** p = &casterDepth)
        {
            if (device.Device->CreateDepthStencilState(&casterDepthDesc, p) < 0)
                return false;
        }

        return true;
    }

    public void Dispose()
    {
        shadowBeginGpu.Dispose();
        lightsGpu.Dispose();
        foreach (var view in rtvs.Values)
            ((IUnknown*)view)->Release();
        rtvs.Clear();
        foreach (var shadow in shadows)
            shadow?.Release();
        shadows.Clear();
        shadowLayout = null;
        ComPtrUtil.Release(ref depthSrv);
        depthSrvResource = 0;
        ComPtrUtil.Release(ref maskRtv);
        ComPtrUtil.Release(ref maskSrv);
        ComPtrUtil.Release(ref mask);
        ComPtrUtil.Release(ref backFaces);
        ComPtrUtil.Release(ref casterRaster);
        ComPtrUtil.Release(ref noDepth);
        ComPtrUtil.Release(ref casterDepth);
        frameCb?.Dispose();
        objectCb?.Dispose();
        lightCb?.Dispose();
        drawParamCb?.Dispose();
        biasCb?.Dispose();
        depthCb?.Dispose();
        sphere?.Dispose();
        frameCb = objectCb = lightCb = drawParamCb = biasCb = depthCb = null;
        sphere = null;
    }
}
