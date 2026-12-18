using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Materials;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// Lights Draw3D objects with the game's own code: draws them into a G-buffer of ours in the game's encoding, then
// replays the game's lighting, composite, fog and tone mapping draws of this frame over it. Everything runs on a
// deferred context executed with state restore, so nothing it binds outlives the call.
internal sealed unsafe class RouteAReplay : IDisposable
{
    internal enum Kind : byte
    {
        Lit,
        Gltf,
        GameAsset,
    }

    // A mesh's buffers, or a range of the immediate-mode rings.
    internal readonly record struct Geometry(nint Vb, uint VbOffset, nint Ib, uint IbOffset, DXGI_FORMAT IndexFormat, uint IndexCount, uint StartIndex)
    {
        public static Geometry Of(Mesh mesh)
            => mesh.IsDisposed || mesh.Vb == null || mesh.Ib == null
                ? default
                : new Geometry((nint)mesh.Vb, 0, (nint)mesh.Ib, 0, mesh.IndexFormat, (uint)mesh.IndexCount, 0);
    }

    // Params is the glTF factors or a game material's dye, Surface a game material's map strengths and dye reference.
    internal readonly record struct Item(
        Geometry Geometry,
        Matrix4x4 World,
        Vector4 Color,
        nint BaseSrv,
        nint NormalSrv,
        nint SecondSrv,
        Kind Kind,
        Vector4 Params,
        Vector4 Surface,
        CullMode Cull);

    // A decal of the decal layer: its box, colour, material and exclusion volumes as the scene pass draws it.
    internal readonly record struct DecalItem(Mesh Mesh, Matrix4x4 World, Vector4 Color, MaterialData Material, IReadOnlyList<ExcludeVolume>? ExcludeVolumes);

    // What the decal layer's G-buffer pass reads: the main pass's frame constants, the game's depth, and the copies of
    // the game's normal and material targets.
    internal readonly struct DecalInputs
    {
        public required FrameCBData Frame { get; init; }

        public required nint SceneDepthSrv { get; init; }

        public required nint NormalIdSrv { get; init; }

        public required nint MaterialSrv { get; init; }
    }

    // The layer decals light through.
    public const int DecalLayer = 2;

    internal enum Outcome : byte
    {
        Lit,
        Nothing,
        NoGBuffer,
        NoComposite,
        NoToneMap,
        Failed,
    }

    // Our texture standing in for one of the game's at our size.
    internal sealed class Stand
    {
        public nint Game;
        public ID3D11Texture2D* Texture;
        public D3D11_TEXTURE2D_DESC Desc;
        public readonly Dictionary<DXGI_FORMAT, nint> Rtvs = new();
        public readonly Dictionary<long, nint> Dsvs = new();
        public readonly Dictionary<long, nint> Srvs = new();
        public bool Cleared;

        // A copy of our scene depth standing in for the game's: brought up to date once per replay.
        public bool Synced;

        public void Release()
        {
            foreach (var view in Rtvs.Values)
                ((IUnknown*)view)->Release();
            foreach (var view in Dsvs.Values)
                ((IUnknown*)view)->Release();
            foreach (var view in Srvs.Values)
                ((IUnknown*)view)->Release();

            Rtvs.Clear();
            Dsvs.Clear();
            Srvs.Clear();
            ComPtrUtil.Release(ref Texture);
        }
    }

    // Keyed by the game resource and the layer: each layer is lit through its own targets.
    private readonly Dictionary<(nint Game, int Layer), Stand> stands = new();
    private int layer;
    private bool measuringReplay;
    private bool replayListSubmitted;
    private int? replayConsumedStamp;
    private Draw3DReplayCopies replayCopyTally;
    private readonly List<Item> items = new();
    private readonly List<DecalItem> decals = new();
    private DecalInputs decalInputs;
    private readonly StringBuilder report = new();

    private ID3D11DeviceContext* deferred;

    // The game's occlusion as none, for our pixels: bg_composite reads ambient occlusion from .x (1 is open) and
    // multiplies every light by 1 - .w, the lighting draws read the same texture.
    private ID3D11Texture2D* noOcclusionTexture;
    private ID3D11ShaderResourceView* noOcclusionSrv;

    // The game's occlusion texture this frame: what the lit composite variant binds as g_SamplerOcclusion.
    private nint occlusionGame;

    // Inputs this run read from the capture's copies of game textures the game rewrote afterwards.
    private int keptReads;

    // Whether this run reads the game's occlusion.
    private bool gameOcclusion;

    // Draw3D's lights, drawn before the composite so replayed objects receive them. Set by the owner each frame.
    internal GameLightInject? Lights { get; set; }

    private bool lightsDrawn;
    private GpuBuffer? frameCb;
    private GpuBuffer? objectCb;
    private ID3D11DepthStencilState* gbufferDepth;
    private ID3D11BlendState* gbufferBlend;
    private ID3D11RasterizerState* gbufferRaster;
    private ID3D11RasterizerState* gbufferRasterTwoSided;
    private ID3D11RasterizerState* gbufferRasterFront;
    private ID3D11SamplerState* gbufferSampler;
    private ID3D11DepthStencilState* coverageDepth;
    private ID3D11BlendState* coverageBlend;
    private ID3D11RasterizerState* decalRaster;
    private ID3D11SamplerState* pointClamp;
    private GpuBuffer? actorCb;
    private uint width;
    private uint height;
    private uint gameWidth;
    private uint gameHeight;
    private bool reportArmed;
    private Draw3DReportRequest? pendingTextReport;
    private Draw3DReportRequest? activeTextReport;
    private bool ImageReport => reportArmed && activeTextReport == null;
    private bool Reporting => reportArmed || activeTextReport != null;

    // While a report is armed: what each of our textures holds, for the images the report writes, and why the last
    // draw was skipped.
    private readonly Dictionary<Stand, string> standLabels = new();

    // The report's copies of a stage's output, taken right after it.
    private readonly List<(string Label, nint Texture)> snapshots = new();

    // This replay's scene depth: the game's texture, its shape, and ours.
    private Stand? sceneDepthStand;
    private D3D11_VIEWPORT sceneViewport;

    private nint sceneDepthGame;
    private D3D11_TEXTURE2D_DESC sceneDepthDesc;
    private DXGI_FORMAT sceneDepthViewFormat;
    private string skipReason = string.Empty;
    private bool recording;

    public int LastReplayedDraws { get; private set; }

    public int LastSkippedDraws { get; private set; }

    public int LastItems { get; private set; }

    public Outcome LastOutcome { get; private set; } = Outcome.Nothing;

    // Why the last frame that failed did, for the log.
    public string LastFailure { get; private set; } = string.Empty;

    public bool HasItems => items.Count > 0;

    public void Add(in Item item) => items.Add(item);

    public void AddDecal(in DecalItem decal) => decals.Add(decal);

    public void Clear()
    {
        items.Clear();
        decals.Clear();
    }

    // The decals gathered by AddDecal, lit through their own layer.
    public ID3D11ShaderResourceView* ExecuteDecals(RenderDevice device, ShaderLibrary shaders, GameDrawCapture capture, bool afterFrameBoundary, in Matrix4x4 gameViewProj, Draw3DGameLit options, in DecalInputs inputs)
    {
        decalInputs = inputs;
        return Execute(device, shaders, capture, afterFrameBoundary, in gameViewProj, options, DecalLayer, occlusionHoldsItems: true);
    }

    // The next run logs every replayed draw and what each of its inputs was replaced by.
    public void ArmReport() => reportArmed = true;

    public bool TryArmTextReport(Action<string?> complete, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || pendingTextReport != null || activeTextReport != null || reportArmed)
            return false;

        pendingTextReport = new Draw3DReportRequest(complete, cancellationToken);
        return true;
    }

    private void FinishReport(bool successful = true)
    {
        if (activeTextReport is { } text)
        {
            activeTextReport = null;
            text.Finish(successful ? report.ToString() : null);
        }
        else
        {
            NoireLogger.LogInfo(report.ToString(), "[Draw3D] ");
            reportArmed = false;
        }
    }

    // Returns the display-referred colour of the lit objects, or null when this frame cannot be lit.
    // Layer 0 lights opaque objects, layer 1 translucent ones: each keeps the light of its own nearest surface.
    // gameViewProj is the camera the game's own G-buffer pass drew with, jitter included: the replay runs in the game's
    // pixel grid at the game's size, so every captured constant stands as the game bound it. occlusionHoldsItems says
    // the game's occlusion this frame was computed with the layer's surfaces in it.
    public ID3D11ShaderResourceView* Execute(RenderDevice device, ShaderLibrary shaders, GameDrawCapture capture, bool afterFrameBoundary, in Matrix4x4 gameViewProj, Draw3DGameLit options, int targetLayer = 0, bool occlusionHoldsItems = false)
    {
        layer = targetLayer;
        gameOcclusion = occlusionHoldsItems;
        LastItems = layer == DecalLayer ? decals.Count : items.Count;
        LastReplayedDraws = 0;
        LastSkippedDraws = 0;
        LastCopies = 0;

        if (LastItems == 0)
        {
            LastOutcome = Outcome.Nothing;
            return null;
        }

        var meter = Draw3DDiagnostics.ReplayMeter;
        var frameStamp = capture.FrameStamp;
        measuringReplay = meter.Enabled;
        var requestedStamp = measuringReplay ? capture.StampFor(afterFrameBoundary) : 0;
        replayListSubmitted = false;
        replayConsumedStamp = null;
        replayCopyTally = default;
        long? started = measuringReplay && ReplayPerfMeter.IsSampled(requestedStamp) ? Stopwatch.GetTimestamp() : null;

        if (pendingTextReport is { } textReport)
        {
            pendingTextReport = null;
            if (textReport.Cancellation.IsCancellationRequested)
                textReport.Finish(null);
            else
                activeTextReport = textReport;
        }

        // An image report waits for the recorded timeline.
        var reportWaits = ImageReport && !capture.TimelineReadyFor(afterFrameBoundary);
        if (reportWaits)
        {
            capture.ArmTimeline();
            reportArmed = false;
        }

        try
        {
            var result = Run(device, shaders, capture, afterFrameBoundary, in gameViewProj, options);
            return result;
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, "Draw3D: lighting with the game's lights failed this frame.", "[Draw3D] ");
            LastOutcome = Outcome.Failed;
            LastFailure = ex.Message;
            return null;
        }
        finally
        {
            if (measuringReplay)
                meter.NoteReplay(requestedStamp, frameStamp, replayConsumedStamp, targetLayer, LastReplayedDraws, replayListSubmitted,
                    replayCopyTally, started is { } time ? Stopwatch.GetTimestamp() - time : null);
            measuringReplay = false;
            activeTextReport?.Finish(null);
            activeTextReport = null;
            DiscardRecorded();
            if (reportWaits)
                reportArmed = true;
            if (layer == DecalLayer)
                decals.Clear();
            else
                items.Clear();
        }
    }

    // A run that stopped half way leaves commands on the deferred context. They must never reach the next frame.
    private void DiscardRecorded()
    {
        if (!recording || deferred == null)
            return;

        recording = false;
        ID3D11CommandList* list = null;
        if (deferred->FinishCommandList(0, &list) >= 0 && list != null)
            list->Release();
    }

    // Shadow passes can run at half or quarter resolution before the lit composite.
    internal static D3D11_VIEWPORT SelectSceneViewport(ReadOnlySpan<GameDrawCapture.Record> records, uint width, uint height)
    {
        D3D11_VIEWPORT fallback = default;
        foreach (var r in records)
        {
            if (r.IsCopy || r.Post != GameDrawCapture.PostStage.None || r.TargetCount == 0)
                continue;

            var target = r.Targets[0];
            var vp = r.Viewport;
            if (target.Resource == 0 || target.Width != width || target.Height != height
                || !float.IsFinite(vp.Width) || !float.IsFinite(vp.Height) || vp.Width <= 0f || vp.Height <= 0f)
                continue;

            if (r.Package == GameShaderIdentity.BgComposite && r.Variant == GameShaderIdentity.CompositeLitVariant)
                return vp;

            if (fallback.Width == 0f || r.Package == GameShaderIdentity.BgComposite)
                fallback = vp;
        }

        return fallback.Width > 0f ? fallback : new D3D11_VIEWPORT { Width = width, Height = height, MaxDepth = 1f };
    }

    // Replay skips the game's upscaler, so the display and scene grids can differ.
    internal static bool CanAdjustTone(GameDrawCapture.Record toneMap, GameDrawCapture.Record adjust)
        => toneMap.TargetCount > 0 && adjust.TargetCount == 1
           && toneMap.Targets[0].Resource != adjust.Targets[0].Resource
           && toneMap.Targets[0].Width == adjust.Targets[0].Width && toneMap.Targets[0].Height == adjust.Targets[0].Height
           && toneMap.Viewport.TopLeftX == adjust.Viewport.TopLeftX && toneMap.Viewport.TopLeftY == adjust.Viewport.TopLeftY
           && toneMap.Viewport.Width == adjust.Viewport.Width && toneMap.Viewport.Height == adjust.Viewport.Height;

    private ID3D11ShaderResourceView* Run(RenderDevice device, ShaderLibrary shaders, GameDrawCapture capture, bool afterFrameBoundary, in Matrix4x4 viewProj, Draw3DGameLit options)
    {
        if (!capture.HasGBufferFor(afterFrameBoundary))
        {
            LastOutcome = Outcome.NoGBuffer;
            return null;
        }

        var records = capture.RecordsFor(afterFrameBoundary);
        if (measuringReplay && !records.IsEmpty)
            replayConsumedStamp = capture.StampFor(afterFrameBoundary);
        var compositeAt = -1;
        var toneMapAt = -1;
        occlusionGame = 0;
        keptReads = 0;
        lightsDrawn = false;
        for (var i = 0; i < records.Length; i++)
        {
            if (records[i].Package == GameShaderIdentity.BgComposite)
            {
                compositeAt = i;
                if (occlusionGame == 0 && records[i].Variant == GameShaderIdentity.CompositeLitVariant)
                    occlusionGame = GameDrawCapture.ResourceOf((ID3D11ShaderResourceView*)records[i].PsSrvs[GameShaderIdentity.CompositeOcclusionSlot]);
            }

            if (records[i].Post == GameDrawCapture.PostStage.ToneMap)
                toneMapAt = i;
        }

        if (compositeAt < 0)
        {
            LastOutcome = Outcome.NoComposite;
            return null;
        }

        if (toneMapAt < compositeAt)
        {
            LastOutcome = Outcome.NoToneMap;
            return null;
        }

        if (!EnsureResources(device))
        {
            LastOutcome = Outcome.Failed;
            return null;
        }

        LastFailure = string.Empty;

        // Our textures are the game's size: its constants then map our pixels as they map its own.
        var gameTargets = capture.GBufferTargets;
        if (width != gameTargets[0].Width || height != gameTargets[0].Height)
        {
            ReleaseStands();
            width = gameTargets[0].Width;
            height = gameTargets[0].Height;
        }

        sceneViewport = SelectSceneViewport(records, width, height);

        foreach (var (key, stand) in stands)
        {
            if (key.Layer == layer)
            {
                stand.Cleared = false;
                stand.Synced = false;
            }
        }

        var ctx = deferred;
        recording = true;
        var gbuffer = capture.GBufferTargets;
        gameWidth = gbuffer[0].Width;
        gameHeight = gbuffer[0].Height;
        var gameDepth = capture.GBufferDepth;

        // The game's own G-buffer formats, cleared as the game clears them. A slot the game left empty stays empty.
        var gbufferRtvs = stackalloc ID3D11RenderTargetView*[8];
        for (var i = 0; i < gbuffer.Length; i++)
        {
            gbufferRtvs[i] = null;
            if (gbuffer[i].Resource == 0)
                continue;

            var stand = StandFor(device, gbuffer[i].Resource);
            gbufferRtvs[i] = stand != null ? Rtv(device, stand, gbuffer[i].ViewFormat) : null;
            if (gbufferRtvs[i] == null)
            {
                LastOutcome = Outcome.Failed;
                LastFailure = stand == null
                    ? $"no texture of ours for G-buffer target {i} ({gbuffer[i].ViewFormat}, {gbuffer[i].Width}x{gbuffer[i].Height})"
                    : $"no view of G-buffer target {i} as {gbuffer[i].ViewFormat}";
                return null;
            }

            ClearOnce(ctx, capture, stand!, gbufferRtvs[i]);
        }

        var depthStand = StandFor(device, gameDepth.Resource);
        var gbufferDsv = depthStand != null ? Dsv(device, depthStand, gameDepth.ViewFormat, readOnly: false) : null;
        if (gbufferDsv == null)
        {
            LastOutcome = Outcome.Failed;
            LastFailure = depthStand == null
                ? $"no texture of ours for the scene depth ({gameDepth.ViewFormat}, {gameDepth.Width}x{gameDepth.Height})"
                : $"no depth view as {gameDepth.ViewFormat}";
            return null;
        }

        ctx->ClearDepthStencilView(gbufferDsv, (uint)(D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH | D3D11_CLEAR_FLAG.D3D11_CLEAR_STENCIL), 0f, 0);
        depthStand!.Cleared = true;
        sceneDepthStand = depthStand;
        sceneDepthGame = gameDepth.Resource;
        sceneDepthViewFormat = gameDepth.ViewFormat;
        D3D11_TEXTURE2D_DESC depthDesc;
        ((ID3D11Texture2D*)gameDepth.Resource)->GetDesc(&depthDesc);
        sceneDepthDesc = depthDesc;

        if (layer == DecalLayer)
            DrawDecalGBuffer(device, shaders, ctx, gbufferRtvs, (uint)gbuffer.Length, gbufferDsv, options);
        else
            DrawGBuffer(device, shaders, ctx, gbufferRtvs, (uint)gbuffer.Length, gbufferDsv, in viewProj, options);

        if (ImageReport)
            Snapshot(device, ctx, depthStand, "stencil_after_our_gbuffer");

        if (Reporting)
        {
            report.Clear().AppendLine($"Route A replay, layer {layer}, {records.Length} captured draws, our size {width}x{height}, G-buffer {gbuffer[0].Width}x{gbuffer[0].Height}:");
            standLabels.Clear();
            for (var i = 0; i < gbuffer.Length; i++)
            {
                if (StandFor(device, gbuffer[i].Resource) is { } gbufferStand)
                    standLabels[gbufferStand] = $"gbuffer{i}";
            }
        }

        Stand? hdr = null;
        Stand? color = null;
        var colorFormat = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN;
        var programs = default(ReplayProgramBindings);

        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];
            if (record.IsCopy)
            {
                ReplayCopy(device, ctx, record, i);
                continue;
            }

            if (record.Post == GameDrawCapture.PostStage.None && i > compositeAt)
                continue;

            if (!lightsDrawn && record.Package == GameShaderIdentity.BgComposite && record.Variant == GameShaderIdentity.CompositeLitVariant)
            {
                lightsDrawn = true;
                programs.Invalidate();
                DrawLights(device, shaders, ctx, capture, record);
            }

            Stand? input = record.Post switch
            {
                GameDrawCapture.PostStage.ToneMap => hdr,
                GameDrawCapture.PostStage.ToneAdjust => color,
                _ => null,
            };

            if (record.Post == GameDrawCapture.PostStage.ToneAdjust && (color == null || !CanAdjustTone(records[toneMapAt], record)))
            {
                LastSkippedDraws++;
                if (Reporting)
                    report.AppendLine("  [ToneAdjust] skipped: missing, aliased or differently sized tone-map output");
                continue;
            }

            var output = Replay(device, ctx, capture, record, input, ref programs);
            if (output == null)
            {
                LastSkippedDraws++;
                if (Reporting)
                    report.AppendLine($"  [{Label(record)}] skipped: {skipReason}");
                continue;
            }

            LastReplayedDraws++;
            if (Reporting)
                standLabels[output] = $"{i:D3}_{Label(record)}";
            if (ImageReport && (record.Package == GameShaderIdentity.BgComposite || record.Post != GameDrawCapture.PostStage.None))
                Snapshot(device, ctx, output, $"{i:D3}_{Label(record)}_after");

            if (i == compositeAt)
                hdr = output;
            else if (i > compositeAt && hdr == null)
                break;
            else if (record.Post is GameDrawCapture.PostStage.ToneMap or GameDrawCapture.PostStage.ToneAdjust)
            {
                color = output;
                colorFormat = record.Targets[0].ViewFormat;
            }
        }

        if (hdr == null || color == null)
        {
            LastOutcome = hdr == null ? Outcome.Failed : Outcome.NoToneMap;
            if (hdr == null)
                LastFailure = "the composite was not replayed";
            if (Reporting)
                FinishReport(successful: false);

            return null;
        }

        MarkCoverage(device, shaders, ctx, color, colorFormat);

        recording = false;
        ID3D11CommandList* list = null;
        if (ctx->FinishCommandList(0, &list) < 0 || list == null)
        {
            LastOutcome = Outcome.Failed;
            LastFailure = "the recorded commands could not be finished";
            return null;
        }

        device.Context->ExecuteCommandList(list, 1);
        replayListSubmitted = true;
        list->Release();

        if (Reporting)
        {
            if (ImageReport)
            {
                DumpStands(device);
                ReportCamera(device, records, in viewProj);
            }

            report.AppendLine($"Game textures the game rewrote after a lighting draw read them, replayed as read: {keptReads} reads, {capture.KeptThisFrame} copies.");
            report.AppendLine(gameOcclusion ? "Occlusion: the game's, computed with this layer's surfaces in it." : "Occlusion: none (the game's did not hold this layer's surfaces this frame).");
            if (ImageReport)
            {
                foreach (var line in capture.TakeTimeline(occlusionGame))
                    report.AppendLine(line);
            }

            FinishReport();
        }

        LastOutcome = Outcome.Lit;
        return Srv(device, color, null);
    }

    // Our objects in the game's G-buffer layout, with the camera our scene pass draws with.
    private void DrawGBuffer(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx, ID3D11RenderTargetView** rtvs, uint count, ID3D11DepthStencilView* dsv, in Matrix4x4 viewProj, Draw3DGameLit options)
    {
        ctx->OMSetRenderTargets(count, rtvs, dsv);
        var viewport = sceneViewport;
        ctx->RSSetViewports(1, &viewport);
        ctx->RSSetState(gbufferRaster);
        ctx->OMSetDepthStencilState(gbufferDepth, options.Stencil);
        var blendFactor = stackalloc float[4];
        ctx->OMSetBlendState(gbufferBlend, blendFactor, 0xFFFFFFFF);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

        var frame = default(FrameCBData);
        frame.ViewProj = Matrix4x4.Transpose(viewProj);
        frameCb!.UpdateConstant(ctx, frame);
        var cb = frameCb.Buffer;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        var ocb = objectCb!.Buffer;
        ctx->VSSetConstantBuffers(1, 1, &ocb);
        ctx->PSSetConstantBuffers(1, 1, &ocb);
        var sampler = gbufferSampler;
        ctx->PSSetSamplers(1, 1, &sampler);

        foreach (var item in items)
        {
            var geometry = item.Geometry;
            if (geometry.Vb == 0 || geometry.Ib == 0 || geometry.IndexCount == 0)
                continue;

            var gltf = item.Kind == Kind.Gltf;
            var game = item.Kind == Kind.GameAsset;
            var textured = item.BaseSrv != 0;
            var maps = !gltf && item.NormalSrv != 0 && item.SecondSrv != 0;
            var pipeline = gltf ? shaders.GetGameGBufferGltf(device) : shaders.GetGameGBuffer(device, textured, maps);
            if (pipeline == null)
                continue;

            // Slot meanings are GameGBuffer.hlsl's, the same as the G-buffer injection's for a game material.
            var obj = default(ObjectCBData);
            obj.World = Matrix4x4.Transpose(item.World);
            // Opaque in this G-buffer: the scene pass applies the alpha.
            obj.BaseColor = item.Color with { W = 1f };
            obj.Params0 = new Vector4(options.MaterialParams, options.MaterialOverride);
            obj.Params1 = options.Misc;
            obj.Params2 = new Vector4(game && item.Surface.X > 0f ? item.Surface.X : 1f, options.ShadingModelId / 255f, game ? item.Surface.Z : 0f, options.MaterialCeiling);
            obj.Params3 = gltf || game ? item.Params : Vector4.Zero;
            obj.OutlineColor = options.AlbedoOverride;
            objectCb.UpdateConstant(ctx, obj);

            ctx->IASetInputLayout(pipeline.Layout);
            ctx->VSSetShader(pipeline.Vs, null, 0);
            ctx->PSSetShader(pipeline.Ps, null, 0);

            var srvs = stackalloc ID3D11ShaderResourceView*[5];
            srvs[0] = null;
            srvs[1] = (ID3D11ShaderResourceView*)item.BaseSrv;
            srvs[2] = null;
            srvs[3] = null;
            srvs[4] = (ID3D11ShaderResourceView*)item.NormalSrv;
            ctx->PSSetShaderResources(0, 5, srvs);
            var second = (ID3D11ShaderResourceView*)item.SecondSrv;
            ctx->PSSetShaderResources(5, 1, &second);

            ctx->RSSetState(item.Cull switch
            {
                CullMode.None => gbufferRasterTwoSided,
                CullMode.Front => gbufferRasterFront,
                _ => gbufferRaster,
            });

            var vb = (ID3D11Buffer*)geometry.Vb;
            var stride = (uint)sizeof(Vertex3D);
            var offset = geometry.VbOffset;
            ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
            ctx->IASetIndexBuffer((ID3D11Buffer*)geometry.Ib, geometry.IndexFormat, geometry.IbOffset);
            ctx->DrawIndexed(geometry.IndexCount, geometry.StartIndex, 0);
        }
    }

    // The decals over the game's surface: its normal, material and depth under each decal pixel, the decal's colour as
    // albedo, character pixels left out.
    private void DrawDecalGBuffer(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx, ID3D11RenderTargetView** rtvs, uint count, ID3D11DepthStencilView* dsv, Draw3DGameLit options)
    {
        ctx->OMSetRenderTargets(count, rtvs, dsv);
        var viewport = sceneViewport;
        ctx->RSSetViewports(1, &viewport);
        ctx->RSSetState(decalRaster);
        ctx->OMSetDepthStencilState(gbufferDepth, options.Stencil);
        var blendFactor = stackalloc float[4];
        ctx->OMSetBlendState(gbufferBlend, blendFactor, 0xFFFFFFFF);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);

        // In the game's pixel grid: a pixel reads the game's depth and G-buffer copies at itself.
        var frame = decalInputs.Frame;
        frame.Viewport = new Vector4(viewport.Width, viewport.Height, 1f / viewport.Width, 1f / viewport.Height);
        frame.DepthUv = new Vector4(viewport.Width / width, viewport.Height / height, frame.DepthUv.Z, frame.DepthUv.W);
        frame.DepthJitter = new Vector4(0f, 0f, frame.DepthJitter.Z, frame.DepthJitter.W);
        frameCb!.UpdateConstant(ctx, frame);
        var cb = frameCb.Buffer;
        ctx->VSSetConstantBuffers(0, 1, &cb);
        ctx->PSSetConstantBuffers(0, 1, &cb);
        var ocb = objectCb!.Buffer;
        ctx->VSSetConstantBuffers(1, 1, &ocb);
        ctx->PSSetConstantBuffers(1, 1, &ocb);
        var acb = actorCb!.Buffer;
        ctx->PSSetConstantBuffers(2, 1, &acb);

        var samplers = stackalloc ID3D11SamplerState*[2] { pointClamp, gbufferSampler };
        ctx->PSSetSamplers(0, 2, samplers);

        var srvs = stackalloc ID3D11ShaderResourceView*[6];
        srvs[0] = (ID3D11ShaderResourceView*)decalInputs.SceneDepthSrv;
        srvs[1] = null;
        srvs[2] = null;
        srvs[3] = null;
        srvs[4] = (ID3D11ShaderResourceView*)decalInputs.NormalIdSrv;
        srvs[5] = (ID3D11ShaderResourceView*)decalInputs.MaterialSrv;
        ctx->PSSetShaderResources(0, 6, srvs);

        foreach (var decal in decals)
        {
            if (decal.Mesh is not { IndexCount: > 0, IsDisposed: false } mesh || mesh.Vb == null || mesh.Ib == null)
                continue;

            var textured = decal.Material.Textured;
            if (shaders.GetGroundDecalReplay(device, textured) is not { } pipeline || !Matrix4x4.Invert(decal.World, out var invWorld))
                continue;

            var obj = new ObjectCBData
            {
                World = Matrix4x4.Transpose(decal.World),
                InvWorld = Matrix4x4.Transpose(invWorld),
                BaseColor = decal.Color,
                Params0 = decal.Material.Params0,
                Params1 = decal.Material.Params1,
                Params2 = new Vector4(0f, 0f, decal.Material.OutlineScaleRef, 0f),
                OutlineColor = decal.Material.DecalOutlineColor,
            };
            objectCb.UpdateConstant(ctx, obj);
            var actors = ScenePass.ActorVolumes(decal.ExcludeVolumes, 0u);
            actorCb.UpdateConstant(ctx, actors);

            ctx->IASetInputLayout(pipeline.Layout);
            ctx->VSSetShader(pipeline.Vs, null, 0);
            ctx->PSSetShader(pipeline.Ps, null, 0);
            var texture = textured ? (ID3D11ShaderResourceView*)decal.Material.TexSrv : null;
            ctx->PSSetShaderResources(1, 1, &texture);

            var vb = mesh.Vb;
            var stride = (uint)sizeof(Vertex3D);
            var offset = 0u;
            ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
            ctx->IASetIndexBuffer(mesh.Ib, mesh.IndexFormat, 0);
            ctx->DrawIndexed((uint)mesh.IndexCount, 0, 0);
        }
    }

    // Re-issues one captured draw over our targets. Returns the stand it wrote its first target into.
    private Stand? Replay(RenderDevice device, ID3D11DeviceContext* ctx, GameDrawCapture capture, GameDrawCapture.Record record, Stand? input, ref ReplayProgramBindings programs)
    {
        var rtvs = stackalloc ID3D11RenderTargetView*[GameDrawCapture.MaxTargets];
        Stand? first = null;
        for (var t = 0; t < GameDrawCapture.MaxTargets; t++)
        {
            rtvs[t] = null;
            if (t >= record.TargetCount || record.Targets[t].Resource == 0)
                continue;

            var stand = StandFor(device, record.Targets[t].Resource);
            if (stand == null)
            {
                skipReason = $"no texture of ours for target {t} ({record.Targets[t].ViewFormat}, {record.Targets[t].Width}x{record.Targets[t].Height})";
                return null;
            }

            rtvs[t] = Rtv(device, stand, record.Targets[t].ViewFormat);
            if (rtvs[t] == null)
            {
                skipReason = $"no view of target {t} as {record.Targets[t].ViewFormat}";
                return null;
            }

            ClearOnce(ctx, capture, stand, rtvs[t]);
            first ??= stand;
        }

        if (first == null)
        {
            skipReason = "no target";
            return null;
        }

        ID3D11DepthStencilView* dsv = null;
        if (record.DepthTarget.Resource != 0)
        {
            if (DepthStandFor(device, ctx, record.DepthTarget.Resource) is not { } depthStand)
            {
                skipReason = $"depth is not the scene's ({record.DepthTarget.Width}x{record.DepthTarget.Height})";
                return null;
            }

            dsv = Dsv(device, depthStand, record.DepthTarget.ViewFormat, record.ReadOnlyDepth);
            if (dsv == null)
            {
                skipReason = $"no depth view as {record.DepthTarget.ViewFormat}";
                return null;
            }
        }

        if (Reporting)
            report.Append($"  [{(record.Post != GameDrawCapture.PostStage.None ? record.Post.ToString() : $"pkg {record.Package} ps {record.Variant}")}] {record.Args.Kind} {record.Args.Count}x{record.Args.Instances}, targets {record.TargetCount} ({record.Targets[0].ViewFormat}), depth {(dsv != null ? record.ReadOnlyDepth ? "read-only" : "write" : "none")}, {DescribeStates(record)}, inputs:");

        // Input assembly and shaders exactly as the game had them.
        ctx->IASetInputLayout(record.Layout);
        ctx->IASetPrimitiveTopology(record.Topology);
        var vbs = stackalloc ID3D11Buffer*[GameDrawCapture.MaxVertexBuffers];
        for (var v = 0; v < GameDrawCapture.MaxVertexBuffers; v++)
            vbs[v] = (ID3D11Buffer*)record.Vbs[v];
        fixed (uint* strides = record.VbStrides)
        fixed (uint* offsets = record.VbOffsets)
            ctx->IASetVertexBuffers(0, GameDrawCapture.MaxVertexBuffers, vbs, strides, offsets);
        ctx->IASetIndexBuffer(record.Ib, record.IbFormat, record.IbOffset);
        programs.Bind(ctx, record.Vs, record.Ps);

        // Every constant buffer as the game had it bound, copied on the GPU at the draw.
        var cbs = stackalloc ID3D11Buffer*[GameDrawCapture.MaxConstantBuffers];
        for (var c = 0; c < GameDrawCapture.MaxConstantBuffers; c++)
            cbs[c] = (ID3D11Buffer*)record.VsCbCopies[c];
        ctx->VSSetConstantBuffers(0, GameDrawCapture.MaxConstantBuffers, cbs);
        for (var c = 0; c < GameDrawCapture.MaxConstantBuffers; c++)
            cbs[c] = (ID3D11Buffer*)record.PsCbCopies[c];
        ctx->PSSetConstantBuffers(0, GameDrawCapture.MaxConstantBuffers, cbs);

        var srvs = stackalloc ID3D11ShaderResourceView*[GameDrawCapture.MaxResources];
        for (var s = 0; s < GameDrawCapture.MaxResources; s++)
            srvs[s] = Substitute(device, ctx, record, s, input);
        if (record.Post == GameDrawCapture.PostStage.ToneAdjust && srvs[0] == null)
        {
            skipReason = "no readable tone-map color in t0";
            if (Reporting)
                report.AppendLine();
            return null;
        }
        ctx->PSSetShaderResources(0, GameDrawCapture.MaxResources, srvs);

        var samplers = stackalloc ID3D11SamplerState*[GameDrawCapture.MaxResources];
        for (var s = 0; s < GameDrawCapture.MaxResources; s++)
            samplers[s] = (ID3D11SamplerState*)record.PsSamplers[s];
        ctx->PSSetSamplers(0, GameDrawCapture.MaxResources, samplers);

        ctx->RSSetState(record.Rasterizer);
        // The game's own viewport: our textures are its size.
        var viewport = record.Viewport;
        ctx->RSSetViewports(1, &viewport);
        var scissor = new RECT { right = (int)first.Desc.Width, bottom = (int)first.Desc.Height };
        ctx->RSSetScissorRects(1, &scissor);

        fixed (float* factor = record.BlendFactor)
            ctx->OMSetBlendState(record.Blend, factor, record.SampleMask);
        ctx->OMSetDepthStencilState(record.DepthStencil, record.StencilRef);
        ctx->OMSetRenderTargets(GameDrawCapture.MaxTargets, rtvs, dsv);

        var args = record.Args;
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

        // A target read by the next draw must not stay bound for output.
        var nullRtvs = stackalloc ID3D11RenderTargetView*[GameDrawCapture.MaxTargets];
        ctx->OMSetRenderTargets(GameDrawCapture.MaxTargets, nullRtvs, null);

        if (Reporting)
            report.AppendLine();

        return first;
    }

    // The depth, stencil and blend a draw ran with, short.
    private static string DescribeStates(GameDrawCapture.Record record)
    {
        var text = new StringBuilder();
        if (record.DepthStencil != null)
        {
            D3D11_DEPTH_STENCIL_DESC ds;
            record.DepthStencil->GetDesc(&ds);
            text.Append(ds.DepthEnable != 0 ? $"z {ds.DepthFunc.ToString().Replace("D3D11_COMPARISON_", string.Empty)}{(ds.DepthWriteMask != 0 ? " write" : string.Empty)}" : "z off");
            if (ds.StencilEnable != 0)
                text.Append($", stencil {ds.FrontFace.StencilFunc.ToString().Replace("D3D11_COMPARISON_", string.Empty)} ref 0x{record.StencilRef:X2} mask 0x{ds.StencilReadMask:X2}");
        }
        else
        {
            text.Append("z default");
        }

        if (record.Blend != null)
        {
            D3D11_BLEND_DESC blend;
            record.Blend->GetDesc(&blend);
            var target = blend.RenderTarget[0];
            text.Append(target.BlendEnable != 0 ? $", blend {target.SrcBlend.ToString().Replace("D3D11_BLEND_", string.Empty)}/{target.DestBlend.ToString().Replace("D3D11_BLEND_", string.Empty)} mask 0x{target.RenderTargetWriteMask:X}" : $", no blend mask 0x{target.RenderTargetWriteMask:X}");
        }

        return text.ToString();
    }

    private static string Label(GameDrawCapture.Record record)
        => record.Post != GameDrawCapture.PostStage.None ? record.Post.ToString() : $"pkg{record.Package}_ps{record.Variant}";

    // Every texture of the report's frame as an image, each named by the last draw that wrote it, and every stage from
    // the first composite on as it stood right after that stage.
    private void DumpStands(RenderDevice device)
    {
        var folder = Path.Combine(Path.GetTempPath(), "NoireLib_Replay");
        try
        {
            if (Directory.Exists(folder))
            {
                foreach (var old in Directory.GetFiles(folder, "*.bmp"))
                    File.Delete(old);
            }
        }
        catch (IOException)
        {
        }

        report.AppendLine($"Images in {folder}:");
        foreach (var (stand, label) in standLabels)
        {
            var what = GBufferProbe.Dump(device, (nint)stand.Texture, Path.Combine(folder, $"layer{layer}_{label}.bmp"));
            report.AppendLine($"  {label}: {what.Replace('\n', ' ')}");
        }

        foreach (var (label, texture) in snapshots)
        {
            var path = Path.Combine(folder, $"layer{layer}_{label}.bmp");
            var what = label.StartsWith("stencil_", StringComparison.Ordinal)
                ? GBufferProbe.DumpStencil(device, texture, path)
                : GBufferProbe.Dump(device, texture, path);
            report.AppendLine($"  {label}: {what.Replace('\n', ' ')}");
        }

        // The probe's pixel, before the textures are released.
        var px = -1;
        var py = -1;
        foreach (var (stand, label) in standLabels)
        {
            if (label == "gbuffer2" && FindObjectPixel(device, stand.Texture, out px, out py))
                break;
        }

        if (px >= 0)
        {
            report.AppendLine($"At pixel {px},{py} of our objects:");
            foreach (var (stand, label) in standLabels)
                report.AppendLine($"  {label}: {Texel(device, (nint)stand.Texture, px, py)}");
            foreach (var (label, texture) in snapshots)
                report.AppendLine($"  {label}: {Texel(device, texture, px, py)}");
        }
        else
        {
            report.AppendLine("No pixel of our objects found on the albedo target.");
        }

        foreach (var (_, texture) in snapshots)
            ((IUnknown*)texture)->Release();

        snapshots.Clear();
        standLabels.Clear();
    }

    // Our G-buffer is drawn with viewProj; the lighting rebuilds positions from it with the g_CameraParameter it was bound.
    // m_ViewProjectionMatrix is row_major at byte 96 and applied as mul(M, v): our row-vector matrix, transposed.
    private void ReportCamera(RenderDevice device, ReadOnlySpan<GameDrawCapture.Record> records, in Matrix4x4 viewProj)
    {
        foreach (var record in records)
        {
            if (record.IsCopy || record.Package is not (GameShaderIdentity.DirectionalLighting or GameShaderIdentity.PointLighting
                    or GameShaderIdentity.SpotLighting or GameShaderIdentity.PlaneLighting or GameShaderIdentity.LineLighting))
                continue;

            var floats = GpuReadback.Floats(device.Device, device.Context, record.PsCbCopies[CameraSlot], 40);
            if (floats == null)
            {
                report.AppendLine($"Camera: the g_CameraParameter of [{Label(record)}] could not be read.");
                return;
            }

            var ours = Matrix4x4.Transpose(viewProj);
            var largest = 0f;
            for (var i = 0; i < 16; i++)
                largest = Math.Max(largest, Math.Abs(ours[i / 4, i % 4] - floats[24 + i]));

            report.AppendLine($"Camera: our G-buffer's view-projection against the game's at [{Label(record)}], largest difference {largest:G3}");
            report.AppendLine($"  ours  {string.Join(' ', Enumerable.Range(0, 16).Select(i => ours[i / 4, i % 4].ToString("G5", CultureInfo.InvariantCulture)))}");
            report.AppendLine($"  game  {string.Join(' ', Enumerable.Range(24, 16).Select(i => floats[i].ToString("G5", CultureInfo.InvariantCulture)))}");
            return;
        }

        report.AppendLine("Camera: no lighting draw to compare with.");
    }

    // g_CameraParameter's register in every lighting package.
    private const int CameraSlot = 1;

    // Draw3D's lights into our light textures, with the composite's inputs as the replay reads them.
    private void DrawLights(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx, GameDrawCapture capture, GameDrawCapture.Record composite)
    {
        if (Lights is not { Count: > 0 } lights || (capture.PointLightTemplate == null && capture.MaskedPointLightTemplate == null) || sceneDepthStand is not { } depthStand)
            return;

        var diffuseGame = (ID3D11ShaderResourceView*)composite.PsSrvs[3];
        var specularGame = (ID3D11ShaderResourceView*)composite.PsSrvs[4];
        if (diffuseGame == null || specularGame == null
            || StandFor(device, GameDrawCapture.ResourceOf(diffuseGame)) is not { } diffuseStand
            || StandFor(device, GameDrawCapture.ResourceOf(specularGame)) is not { } specularStand)
            return;

        D3D11_SHADER_RESOURCE_VIEW_DESC diffuseDesc, specularDesc;
        diffuseGame->GetDesc(&diffuseDesc);
        specularGame->GetDesc(&specularDesc);
        var diffuse = Rtv(device, diffuseStand, diffuseDesc.Format);
        var specular = Rtv(device, specularStand, specularDesc.Format);
        var depth = Srv(device, depthStand, null);
        if (diffuse == null || specular == null || depth == null)
            return;

        ClearOnce(ctx, capture, diffuseStand, diffuse);
        ClearOnce(ctx, capture, specularStand, specular);

        var inputs = new LightInputs
        {
            Depth = (nint)depth,
            Occlusion = (nint)Substitute(device, ctx, composite, GameShaderIdentity.CompositeOcclusionSlot, null),
            TypeBuffer = composite.PsSrvs[2],
            GBuffer0 = (nint)Substitute(device, ctx, composite, 5, null),
            GBuffer1 = (nint)Substitute(device, ctx, composite, 6, null),
            GBuffer2 = (nint)Substitute(device, ctx, composite, 7, null),
            GBuffer3 = (nint)Substitute(device, ctx, composite, 8, null),
            GBuffer4 = (nint)Substitute(device, ctx, composite, 9, null),
            Common = composite.PsCbCopies[0],
            Camera = composite.PsCbCopies[1],
            Viewport = composite.Viewport,
            Width = diffuseStand.Desc.Width,
            Height = diffuseStand.Desc.Height,
        };

        var drawn = lights.DrawAll(device, shaders, ctx, capture, diffuse, specular, in inputs, inGameFrame: false, out var shadowed);
        if (Reporting)
            report.AppendLine($"  [Draw3D lights] {drawn} drawn, {shadowed} with a shadow");
    }

    // A pixel of our objects: the one nearest their centre on the albedo target.
    private static bool FindObjectPixel(RenderDevice device, ID3D11Texture2D* albedo, out int px, out int py)
    {
        px = py = -1;
        D3D11_TEXTURE2D_DESC desc;
        albedo->GetDesc(&desc);
        if (desc.Format is not (DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_TYPELESS or DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM or DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_TYPELESS))
            return false;

        var staging = desc;
        staging.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
        staging.BindFlags = 0;
        staging.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
        staging.MiscFlags = 0;
        ID3D11Texture2D* copy = null;
        if (device.Device->CreateTexture2D(&staging, null, &copy) < 0 || copy == null)
            return false;

        try
        {
            device.Context->CopyResource((ID3D11Resource*)copy, (ID3D11Resource*)albedo);
            D3D11_MAPPED_SUBRESOURCE mapped;
            if (device.Context->Map((ID3D11Resource*)copy, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped) < 0)
                return false;

            try
            {
                long sx = 0, sy = 0, n = 0;
                for (var y = 0; y < desc.Height; y++)
                {
                    var row = (byte*)mapped.pData + (y * mapped.RowPitch);
                    for (var x = 0; x < desc.Width; x++)
                    {
                        if (row[x * 4] + row[x * 4 + 1] + row[x * 4 + 2] == 0)
                            continue;

                        sx += x;
                        sy += y;
                        n++;
                    }
                }

                if (n == 0)
                    return false;

                var cx = sx / (double)n;
                var cy = sy / (double)n;
                var best = double.MaxValue;
                for (var y = 0; y < desc.Height; y++)
                {
                    var row = (byte*)mapped.pData + (y * mapped.RowPitch);
                    for (var x = 0; x < desc.Width; x++)
                    {
                        if (row[x * 4] + row[x * 4 + 1] + row[x * 4 + 2] == 0)
                            continue;

                        var d = ((x - cx) * (x - cx)) + ((y - cy) * (y - cy));
                        if (d < best)
                        {
                            best = d;
                            px = x;
                            py = y;
                        }
                    }
                }

                return px >= 0;
            }
            finally
            {
                device.Context->Unmap((ID3D11Resource*)copy, 0);
            }
        }
        finally
        {
            copy->Release();
        }
    }

    // A texel as four floats, or the depth and stencil of a depth texture.
    private static string Texel(RenderDevice device, nint resource, int x, int y)
    {
        if (resource == 0)
            return "none";

        var r = (ID3D11Resource*)resource;
        D3D11_RESOURCE_DIMENSION dimension;
        r->GetType(&dimension);
        if (dimension != D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D)
            return $"not a 2D texture ({dimension})";

        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)r)->GetDesc(&desc);
        if (x >= desc.Width || y >= desc.Height)
            return $"{desc.Format} {desc.Width}x{desc.Height}, pixel outside";

        if (desc.Format is DXGI_FORMAT.DXGI_FORMAT_R24G8_TYPELESS or DXGI_FORMAT.DXGI_FORMAT_D24_UNORM_S8_UINT)
        {
            var staging = desc;
            staging.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
            staging.BindFlags = 0;
            staging.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
            staging.MiscFlags = 0;
            staging.MipLevels = 1;
            staging.ArraySize = 1;
            ID3D11Texture2D* copy = null;
            if (device.Device->CreateTexture2D(&staging, null, &copy) < 0 || copy == null)
                return "no staging";

            try
            {
                device.Context->CopySubresourceRegion((ID3D11Resource*)copy, 0, 0, 0, 0, r, 0, null);
                D3D11_MAPPED_SUBRESOURCE mapped;
                if (device.Context->Map((ID3D11Resource*)copy, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped) < 0)
                    return "map failed";

                var value = *(uint*)((byte*)mapped.pData + (y * mapped.RowPitch) + (x * 4));
                device.Context->Unmap((ID3D11Resource*)copy, 0);
                return $"depth {(value & 0xFFFFFF) / 16777215.0:F6} stencil 0x{value >> 24:X2}";
            }
            finally
            {
                copy->Release();
            }
        }

        var samples = new List<Vector4>(1);
        return GBufferProbe.TrySampleAt(device, [resource], x, y, 0, samples)
            ? $"{desc.Format} ({samples[0].X:G4}, {samples[0].Y:G4}, {samples[0].Z:G4}, {samples[0].W:G4})"
            : $"{desc.Format} {desc.Width}x{desc.Height}, not decoded";
    }

    // A copy of what a stage wrote, before the next stage touches it.
    private void Snapshot(RenderDevice device, ID3D11DeviceContext* ctx, Stand stand, string label)
    {
        var desc = stand.Desc;
        desc.BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE;
        ID3D11Texture2D* copy = null;
        if (device.Device->CreateTexture2D(&desc, null, &copy) < 0 || copy == null)
            return;

        ctx->CopyResource((ID3D11Resource*)copy, (ID3D11Resource*)stand.Texture);
        snapshots.Add((label, (nint)copy));
    }

    // The game's copy between two draws, made with our textures.
    private void ReplayCopy(RenderDevice device, ID3D11DeviceContext* ctx, GameDrawCapture.Record record, int index)
    {
        var source = DepthStandFor(device, ctx, record.CopySource)
                     ?? (stands.TryGetValue((record.CopySource, layer), out var produced) ? produced : null);
        if (source == null)
        {
            if (Reporting)
                report.AppendLine($"  [copy] skipped: from a texture no replayed draw produced");
            return;
        }

        var destination = StandFor(device, record.CopyDestination);
        if (destination == null || destination == source || destination.Desc.Width != source.Desc.Width
            || destination.Desc.Height != source.Desc.Height || destination.Desc.Format != source.Desc.Format)
        {
            if (Reporting)
                report.AppendLine($"  [copy] skipped: no matching texture of ours to copy into");
            return;
        }

        ctx->CopyResource((ID3D11Resource*)destination.Texture, (ID3D11Resource*)source.Texture);
        if (measuringReplay)
            ReplayPerfMeter.AddTextureCopy(ref replayCopyTally, in source.Desc);
        destination.Cleared = true;
        destination.Synced = true;
        LastCopies++;
        if (Reporting)
        {
            report.AppendLine($"  [copy] {source.Desc.Format} {source.Desc.Width}x{source.Desc.Height}");
            standLabels[destination] = $"{index:D3}_copy";
        }
    }

    // Copies replayed in the last frame.
    public int LastCopies { get; private set; }

    // Screen inputs we produce are ours. The game's occlusion is read as the game computed it where it holds the layer's
    // surfaces: decals sit on the world's, and opaque objects are in it when GameAoMerge ran this frame. Otherwise it
    // reads as none. Everything else is the game's.
    private ID3D11ShaderResourceView* Substitute(RenderDevice device, ID3D11DeviceContext* ctx, GameDrawCapture.Record record, int slot, Stand? input)
    {
        var srv = (ID3D11ShaderResourceView*)record.PsSrvs[slot];
        if (srv == null)
            return null;

        // The game's display texture can have been reused since ToneMap.
        if (slot == 0 && record.Post == GameDrawCapture.PostStage.ToneAdjust && input != null)
        {
            var replaced = ToneAdjustView(device.Device, input, srv);
            if (Reporting)
            {
                D3D11_SHADER_RESOURCE_VIEW_DESC from, bound = default;
                srv->GetDesc(&from);
                if (replaced != null)
                    replaced->GetDesc(&bound);
                Note(slot, $"ToneMap (game {from.Format}, replay {(replaced != null ? bound.Format.ToString() : "null")})");
            }

            return replaced;
        }

        var resource = GameDrawCapture.ResourceOf(srv);
        if (resource != 0 && resource == occlusionGame && !gameOcclusion)
        {
            Note(slot, "no occlusion");
            return noOcclusionSrv;
        }

        if (record.PsSrvsAsRead[slot] != 0)
        {
            keptReads++;
            Note(slot, "game, as read");
            return (ID3D11ShaderResourceView*)record.PsSrvsAsRead[slot];
        }

        // The previous stage's output stands in only for a texture no replayed draw or copy produced.
        if (slot == 0 && input != null && !stands.ContainsKey((resource, layer)) && !IsDepthLike(resource))
        {
            var replaced = Srv(device, input, srv);
            Note(slot, "ours (previous stage)");
            return replaced;
        }
        if (DepthStandFor(device, ctx, resource) is { } depth)
        {
            var ours = Srv(device, depth, srv);
            if (ours != null)
            {
                Note(slot, "ours (depth)");
                return ours;
            }
        }

        if (stands.TryGetValue((resource, layer), out var stand))
        {
            var ours = Srv(device, stand, srv);
            if (ours != null)
            {
                Note(slot, "ours");
                return ours;
            }
        }

        if (Reporting && IsScreenSized(resource))
        {
            D3D11_SHADER_RESOURCE_VIEW_DESC desc;
            srv->GetDesc(&desc);
            Note(slot, $"GAME (screen-sized {desc.Format})");
        }
        else
        {
            Note(slot, "game");
        }

        return srv;
    }

    // Our scene depth for the game's, and a copy of it for any other depth texture of the same shape: the game reads
    // a copy of its depth while it tests against the original, and the replay must do both with ours.
    private Stand? DepthStandFor(RenderDevice device, ID3D11DeviceContext* ctx, nint resource)
    {
        if (resource == 0 || sceneDepthStand == null)
            return null;

        if (resource == sceneDepthGame)
            return sceneDepthStand;

        if (!IsDepthLike(resource))
            return null;

        var copy = StandFor(device, resource);
        if (copy == null || copy == sceneDepthStand)
            return copy;

        if (!copy.Synced)
        {
            ctx->CopyResource((ID3D11Resource*)copy.Texture, (ID3D11Resource*)sceneDepthStand.Texture);
            if (measuringReplay)
                ReplayPerfMeter.AddTextureCopy(ref replayCopyTally, in sceneDepthStand.Desc);
            copy.Synced = true;
        }

        return copy;
    }

    private bool IsDepthLike(nint resource)
    {
        var r = (ID3D11Resource*)resource;
        D3D11_RESOURCE_DIMENSION dimension;
        r->GetType(&dimension);
        if (dimension != D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D)
            return false;

        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)r)->GetDesc(&desc);
        return (desc.BindFlags & (uint)D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL) != 0
               && desc.Width == sceneDepthDesc.Width && desc.Height == sceneDepthDesc.Height && desc.Format == sceneDepthDesc.Format;
    }

    private void Note(int slot, string what)
    {
        if (Reporting)
            report.Append($" t{slot}={what}");
    }

    private bool IsScreenSized(nint resource)
    {
        if (resource == 0)
            return false;

        var r = (ID3D11Resource*)resource;
        D3D11_RESOURCE_DIMENSION dimension;
        r->GetType(&dimension);
        if (dimension != D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D)
            return false;

        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)r)->GetDesc(&desc);
        // Same aspect as the screen, at most the screen's size and at least a quarter of it.
        var aspect = width > 0 && height > 0 ? width / (float)height : 0f;
        var theirs = desc.Height > 0 ? desc.Width / (float)desc.Height : 0f;
        return aspect > 0f && MathF.Abs(aspect - theirs) < 0.02f && desc.Width >= 64;
    }

    private Stand? StandFor(RenderDevice device, nint game)
    {
        if (game == 0)
            return null;

        if (stands.TryGetValue((game, layer), out var stand))
            return stand;

        var resource = (ID3D11Resource*)game;
        D3D11_RESOURCE_DIMENSION dimension;
        resource->GetType(&dimension);
        if (dimension != D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D)
            return null;

        D3D11_TEXTURE2D_DESC gameDesc;
        ((ID3D11Texture2D*)resource)->GetDesc(&gameDesc);
        var bind = gameDesc.BindFlags & (uint)(D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET | D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE);
        // A target the game renders at a fraction of its screen is ours at the same fraction of ours.
        var ourWidth = width;
        var ourHeight = height;
        if (gameWidth > 0 && gameHeight > 0 && gameDesc.Width * 2 <= gameWidth + 2 && gameDesc.Height * 2 <= gameHeight + 2)
        {
            ourWidth = Math.Max(1u, (uint)MathF.Round(width * (gameDesc.Width / (float)gameWidth)));
            ourHeight = Math.Max(1u, (uint)MathF.Round(height * (gameDesc.Height / (float)gameHeight)));
        }

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = ourWidth,
            Height = ourHeight,
            MipLevels = 1,
            ArraySize = 1,
            Format = gameDesc.Format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = bind | (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        };

        ID3D11Texture2D* texture = null;
        if (device.Device->CreateTexture2D(&desc, null, &texture) < 0 || texture == null)
            return null;

        stand = new Stand { Game = game, Texture = texture, Desc = desc };
        stands[(game, layer)] = stand;
        return stand;
    }

    private ID3D11RenderTargetView* Rtv(RenderDevice device, Stand stand, DXGI_FORMAT format)
    {
        if (stand.Rtvs.TryGetValue(format, out var view))
            return (ID3D11RenderTargetView*)view;

        var desc = new D3D11_RENDER_TARGET_VIEW_DESC
        {
            Format = format,
            ViewDimension = D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D,
        };

        ID3D11RenderTargetView* created = null;
        if (device.Device->CreateRenderTargetView((ID3D11Resource*)stand.Texture, &desc, &created) < 0)
            return null;

        stand.Rtvs[format] = (nint)created;
        return created;
    }

    private ID3D11DepthStencilView* Dsv(RenderDevice device, Stand stand, DXGI_FORMAT format, bool readOnly)
    {
        var key = ((long)format << 1) | (readOnly ? 1L : 0L);
        if (stand.Dsvs.TryGetValue(key, out var view))
            return (ID3D11DepthStencilView*)view;

        var desc = new D3D11_DEPTH_STENCIL_VIEW_DESC
        {
            Format = format,
            ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D,
            Flags = readOnly ? (uint)(D3D11_DSV_FLAG.D3D11_DSV_READ_ONLY_DEPTH | D3D11_DSV_FLAG.D3D11_DSV_READ_ONLY_STENCIL) : 0u,
        };

        ID3D11DepthStencilView* created = null;
        if (device.Device->CreateDepthStencilView((ID3D11Resource*)stand.Texture, &desc, &created) < 0)
            return null;

        stand.Dsvs[key] = (nint)created;
        return created;
    }

    internal static ID3D11ShaderResourceView* ToneAdjustView(ID3D11Device* device, Stand input, ID3D11ShaderResourceView* original)
    {
        D3D11_SHADER_RESOURCE_VIEW_DESC desc;
        original->GetDesc(&desc);
        if (desc.ViewDimension != D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D)
            return null;

        // An 8-bit display view cannot read FP16, but a compatible sRGB view must keep its transfer function.
        var format = (input.Desc.Format, desc.Format) switch
        {
            (DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_TYPELESS, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB) => desc.Format,
            (DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_TYPELESS, DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB) => desc.Format,
            _ => ReadableFormat(input.Desc.Format),
        };
        return Srv(device, input, format);
    }

    private static ID3D11ShaderResourceView* Srv(RenderDevice device, Stand stand, ID3D11ShaderResourceView* like)
    {
        if (like == null)
            return Srv(device.Device, stand, ReadableFormat(stand.Desc.Format));

        D3D11_SHADER_RESOURCE_VIEW_DESC desc;
        like->GetDesc(&desc);
        return desc.ViewDimension == D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D ? Srv(device.Device, stand, desc.Format) : null;
    }

    private static ID3D11ShaderResourceView* Srv(ID3D11Device* device, Stand stand, DXGI_FORMAT format)
    {
        if (stand.Srvs.TryGetValue((long)format, out var view))
            return (ID3D11ShaderResourceView*)view;

        var desc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = format,
            ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D,
        };
        desc.Texture2D.MipLevels = 1;

        ID3D11ShaderResourceView* created = null;
        if (device->CreateShaderResourceView((ID3D11Resource*)stand.Texture, &desc, &created) < 0)
            return null;

        stand.Srvs[(long)format] = (nint)created;
        return created;
    }

    private static DXGI_FORMAT ReadableFormat(DXGI_FORMAT format) => format switch
    {
        DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_UNORM,
        DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_TYPELESS => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
        _ => GameLightInject.ReadableDepth(format) is var depth and not DXGI_FORMAT.DXGI_FORMAT_UNKNOWN ? depth : format,
    };

    // The first time a frame writes one of our targets it starts from what the game cleared its own to.
    private void ClearOnce(ID3D11DeviceContext* ctx, GameDrawCapture capture, Stand stand, ID3D11RenderTargetView* rtv)
    {
        if (stand.Cleared)
            return;

        stand.Cleared = true;
        capture.TryGetClear(stand.Game, out var value);
        var color = stackalloc float[4] { value.X, value.Y, value.Z, value.W };
        ctx->ClearRenderTargetView(rtv, color);
    }

    // Ready only once everything exists: a half-made set is retried rather than used.
    private bool EnsureResources(RenderDevice device)
    {
        if (deferred != null)
            return true;

        ID3D11DeviceContext* created = null;
        var hr = device.Device->CreateDeferredContext(0, &created);
        if (hr < 0 || created == null)
        {
            LastFailure = $"the deferred context could not be created (0x{hr:X8})";
            return false;
        }

        if (!CreateStates(device))
        {
            created->Release();
            LastFailure = "the replay's buffers and states could not be created";
            return false;
        }

        deferred = created;
        return true;
    }

    private bool CreateStates(RenderDevice device)
    {
        frameCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(FrameCBData));
        objectCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(ObjectCBData));
        actorCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(ActorCBData));

        // Decal boxes draw their back faces, unclipped.
        var decalRasterDesc = default(D3D11_RASTERIZER_DESC);
        decalRasterDesc.FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID;
        decalRasterDesc.CullMode = D3D11_CULL_MODE.D3D11_CULL_FRONT;
        fixed (ID3D11RasterizerState** p = &decalRaster)
        {
            if (device.Device->CreateRasterizerState(&decalRasterDesc, p) < 0)
                return false;
        }

        var pointDesc = default(D3D11_SAMPLER_DESC);
        pointDesc.Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_POINT;
        pointDesc.AddressU = pointDesc.AddressV = pointDesc.AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP;
        pointDesc.MaxLOD = float.MaxValue;
        fixed (ID3D11SamplerState** p = &pointClamp)
        {
            if (device.Device->CreateSamplerState(&pointDesc, p) < 0)
                return false;
        }

        // R, G and B at one, alpha at zero.
        var noOcclusion = 0x00FFFFFFu;
        var texDesc = new D3D11_TEXTURE2D_DESC
        {
            Width = 1,
            Height = 1,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
            Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        };
        var init = new D3D11_SUBRESOURCE_DATA { pSysMem = &noOcclusion, SysMemPitch = 4 };
        fixed (ID3D11Texture2D** p = &noOcclusionTexture)
        {
            if (device.Device->CreateTexture2D(&texDesc, &init, p) < 0)
                return false;
        }

        fixed (ID3D11ShaderResourceView** p = &noOcclusionSrv)
        {
            if (device.Device->CreateShaderResourceView((ID3D11Resource*)noOcclusionTexture, null, p) < 0)
                return false;
        }

        // The G-buffer pass: reversed-Z, the lit stencil mark, no blending.
        var depthDesc = default(D3D11_DEPTH_STENCIL_DESC);
        depthDesc.DepthEnable = 1;
        depthDesc.DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL;
        depthDesc.DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER_EQUAL;
        depthDesc.StencilEnable = 1;
        depthDesc.StencilReadMask = 0xFF;
        depthDesc.StencilWriteMask = 0xFF;
        depthDesc.FrontFace.StencilFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS;
        depthDesc.FrontFace.StencilPassOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_REPLACE;
        depthDesc.FrontFace.StencilFailOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP;
        depthDesc.FrontFace.StencilDepthFailOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP;
        depthDesc.BackFace = depthDesc.FrontFace;
        fixed (ID3D11DepthStencilState** p = &gbufferDepth)
        {
            if (device.Device->CreateDepthStencilState(&depthDesc, p) < 0)
                return false;
        }

        var blendDesc = default(D3D11_BLEND_DESC);
        for (var i = 0; i < 8; i++)
            blendDesc.RenderTarget[i].RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALL;
        fixed (ID3D11BlendState** p = &gbufferBlend)
        {
            if (device.Device->CreateBlendState(&blendDesc, p) < 0)
                return false;
        }

        var rasterDesc = default(D3D11_RASTERIZER_DESC);
        rasterDesc.FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID;
        rasterDesc.CullMode = D3D11_CULL_MODE.D3D11_CULL_BACK;
        rasterDesc.DepthClipEnable = 1;
        fixed (ID3D11RasterizerState** p = &gbufferRaster)
        {
            if (device.Device->CreateRasterizerState(&rasterDesc, p) < 0)
                return false;
        }

        rasterDesc.CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE;
        fixed (ID3D11RasterizerState** p = &gbufferRasterTwoSided)
        {
            if (device.Device->CreateRasterizerState(&rasterDesc, p) < 0)
                return false;
        }

        rasterDesc.CullMode = D3D11_CULL_MODE.D3D11_CULL_FRONT;
        fixed (ID3D11RasterizerState** p = &gbufferRasterFront)
        {
            if (device.Device->CreateRasterizerState(&rasterDesc, p) < 0)
                return false;
        }

        var sampDesc = default(D3D11_SAMPLER_DESC);
        sampDesc.Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        sampDesc.AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP;
        sampDesc.AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP;
        sampDesc.AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP;
        sampDesc.MaxLOD = float.MaxValue;
        fixed (ID3D11SamplerState** p = &gbufferSampler)
        {
            if (device.Device->CreateSamplerState(&sampDesc, p) < 0)
                return false;
        }

        // The coverage mark: a LESS test against our depth, nothing written but the colour's alpha.
        var coverageDepthDesc = default(D3D11_DEPTH_STENCIL_DESC);
        coverageDepthDesc.DepthEnable = 1;
        coverageDepthDesc.DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO;
        coverageDepthDesc.DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS;
        fixed (ID3D11DepthStencilState** p = &coverageDepth)
        {
            if (device.Device->CreateDepthStencilState(&coverageDepthDesc, p) < 0)
                return false;
        }

        var coverageBlendDesc = default(D3D11_BLEND_DESC);
        coverageBlendDesc.RenderTarget[0].RenderTargetWriteMask = (byte)D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALPHA;
        fixed (ID3D11BlendState** p = &coverageBlend)
        {
            if (device.Device->CreateBlendState(&coverageBlendDesc, p) < 0)
                return false;
        }

        return true;
    }

    // Alpha 1 on the result wherever our depth holds a surface, for GameLitAt. Skipped when the result and the depth
    // differ in size, as the post effects can under dynamic resolution: GameLitAt then reads the texel as it is.
    private void MarkCoverage(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx, Stand result, DXGI_FORMAT resultFormat)
    {
        if (sceneDepthStand is not { } depth || depth.Desc.Width != result.Desc.Width || depth.Desc.Height != result.Desc.Height)
            return;

        if (shaders.GetGameLitCoverage(device) is not { } pipeline)
            return;

        var rtv = Rtv(device, result, resultFormat);
        var dsv = Dsv(device, depth, sceneDepthViewFormat, readOnly: true);
        if (rtv == null || dsv == null)
            return;

        var nulls = stackalloc ID3D11ShaderResourceView*[GameDrawCapture.MaxResources];
        ctx->PSSetShaderResources(0, GameDrawCapture.MaxResources, nulls);
        ctx->OMSetRenderTargets(1, &rtv, dsv);
        var viewport = sceneViewport;
        ctx->RSSetViewports(1, &viewport);
        ctx->RSSetState(null);
        ctx->OMSetDepthStencilState(coverageDepth, 0);
        var blendFactor = stackalloc float[4];
        ctx->OMSetBlendState(coverageBlend, blendFactor, 0xFFFFFFFF);
        ctx->IASetInputLayout(null);
        ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        ctx->VSSetShader(pipeline.Vs, null, 0);
        ctx->PSSetShader(pipeline.Ps, null, 0);
        ctx->Draw(3, 0);
        ctx->OMSetRenderTargets(0, null, null);
    }

    private void ReleaseStands()
    {
        foreach (var stand in stands.Values)
            stand.Release();
        stands.Clear();
        sceneDepthStand = null;
        sceneDepthGame = 0;
    }

    public void Dispose()
    {
        pendingTextReport?.Finish(null);
        pendingTextReport = null;
        ReleaseStands();

        frameCb?.Dispose();
        frameCb = null;
        objectCb?.Dispose();
        objectCb = null;
        actorCb?.Dispose();
        actorCb = null;
        ComPtrUtil.Release(ref decalRaster);
        ComPtrUtil.Release(ref pointClamp);

        ComPtrUtil.Release(ref gbufferDepth);
        ComPtrUtil.Release(ref gbufferBlend);
        ComPtrUtil.Release(ref gbufferRaster);
        ComPtrUtil.Release(ref gbufferRasterTwoSided);
        ComPtrUtil.Release(ref gbufferRasterFront);
        ComPtrUtil.Release(ref gbufferSampler);
        ComPtrUtil.Release(ref coverageDepth);
        ComPtrUtil.Release(ref coverageBlend);
        ComPtrUtil.Release(ref noOcclusionSrv);
        ComPtrUtil.Release(ref noOcclusionTexture);
        ComPtrUtil.Release(ref deferred);
    }
}
