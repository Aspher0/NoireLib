using NoireLib.Hooking;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// Render-thread hooks on the game's D3D11 immediate context. Each hook stays disabled until something needs it.
internal sealed unsafe class RenderTargetTap : IDisposable
{
    // ID3D11DeviceContext vtable slots.
    private const int SlotDrawIndexed = 12;
    private const int SlotDraw = 13;
    private const int SlotDrawIndexedInstanced = 20;
    private const int SlotDrawInstanced = 21;
    private const int SlotOmSetRenderTargets = 33;
    private const int SlotRsSetViewports = 44;
    private const int SlotCopySubresourceRegion = 46;
    private const int SlotCopyResource = 47;
    private const int SlotClearRenderTargetView = 50;
    private const int SlotClearDepthStencilView = 53;
    private const int MaxBinds = 640;
    private const int MaxMultiBinds = 32;
    private const int MaxTargetsPerBind = 8;
    // The G-buffer pass binds five. A three-target bind on the same depth carries a different layout.
    private const int GBufferMinTargets = 5;
    private const int CaptureWarmupFrames = 6;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void OmSetRenderTargetsFn(nint context, uint numViews, nint ppRenderTargetViews, nint pDepthStencilView);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void DrawIndexedFn(nint context, uint indexCount, uint startIndex, int baseVertex);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void DrawFn(nint context, uint vertexCount, uint startVertex);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void DrawIndexedInstancedFn(nint context, uint indexCountPerInstance, uint instanceCount, uint startIndex, int baseVertex, uint startInstance);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void DrawInstancedFn(nint context, uint vertexCountPerInstance, uint instanceCount, uint startVertex, uint startInstance);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void RsSetViewportsFn(nint context, uint numViewports, nint pViewports);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ClearRenderTargetViewFn(nint context, nint rtv, nint color);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ClearDepthStencilViewFn(nint context, nint dsv, uint flags, float depth, byte stencil);

    private delegate void CopyResourceFn(nint context, nint destination, nint source);

    private delegate void CopySubresourceRegionFn(nint context, nint destination, uint destinationSubresource, uint x, uint y, uint z, nint source, uint sourceSubresource, nint sourceBox);

    private readonly record struct Bind(uint NumViews, nint Rtv0Resource, DXGI_FORMAT Format, uint Width, uint Height, bool HasDsv, bool IsBackbuffer, int DrawCount);

    private readonly record struct TargetInfo(nint Resource, DXGI_FORMAT Format, uint Width, uint Height);

    private NoireHook<OmSetRenderTargetsFn>? omHook;
    private NoireHook<DrawIndexedFn>? drawIndexedHook;
    private NoireHook<DrawFn>? drawHook;
    private NoireHook<DrawIndexedInstancedFn>? drawIndexedInstancedHook;
    private NoireHook<DrawInstancedFn>? drawInstancedHook;
    private NoireHook<RsSetViewportsFn>? rsSetViewportsHook;
    private NoireHook<ClearRenderTargetViewFn>? clearRtvHook;
    private NoireHook<ClearDepthStencilViewFn>? clearDsvHook;
    private ClearDepthStencilViewFn? clearDsvDetour;
    private NoireHook<CopyResourceFn>? copyResourceHook;
    private CopyResourceFn? copyResourceDetour;
    private NoireHook<CopySubresourceRegionFn>? copyRegionHook;
    private CopySubresourceRegionFn? copyRegionDetour;

    // Above 0 while this tap's own callbacks copy textures on the game's context: those copies are not the game's.
    private int ownWork;
    private RenderDevice? device;
    private OmSetRenderTargetsFn? omDetour;
    private DrawIndexedFn? drawIndexedDetour;
    private DrawFn? drawDetour;
    private DrawIndexedInstancedFn? drawIndexedInstancedDetour;
    private DrawInstancedFn? drawInstancedDetour;
    private RsSetViewportsFn? rsSetViewportsDetour;
    private ClearRenderTargetViewFn? clearRtvDetour;
    private nint gameContext;

    private readonly Bind[] binds = new Bind[MaxBinds];
    private int bindCount;

    private ShadowProbe? shadowProbe;
    private Func<string>? onShadowProbeSummary;

    private readonly int[] multiBindAt = new int[MaxMultiBinds];
    private readonly TargetInfo[] multiBindTargets = new TargetInfo[MaxMultiBinds * MaxTargetsPerBind];
    private readonly int[] multiBindCounts = new int[MaxMultiBinds];
    private int multiBindCount;
    private int drawCounter;
    private volatile int state; // 0 = idle, 1 = warming up, 2 = capturing
    private int warmupLeft;
    private readonly object bindArmGate = new();
    private Draw3DReportRequest? bindReport;

    // Each dump is a full-resolution copy and a synchronous map. The frame stalls.
    private const int MaxFrameDumps = 16;
    private int dumpFrom = -1;
    private int dumpCount;
    private int dumpStride;
    private int dumpsWritten;
    private string dumpFolder = string.Empty;

    // A frame has no fixed length. Bind indices do not carry across runs.
    private int lastFrameBindCount;

    private readonly nint[] knownBackbuffers = new nint[8];
    private int knownBackbufferCount;

    private nint presentBuffer;
    private nint candidatePresentBuffer;    // RTV seen right before a swapchain bind this frame
    private nint lastNonBackbufferRtv;
    private int presentBufferBinds;
    private int presentBufferBindsLastFrame;
    private bool attemptedThisFrame;
    private bool acceptedThisFrame;
    private bool acceptedLastFrame;
    private bool sawDepthBindLastFrame;
    private int injectedAtBind;
    private int injectedAtBindLastFrame;
    private InjectRule injectedByLastFrame;
    private InjectRule injectedBy;
    private bool sawDepthBindThisFrame;
    private volatile bool injecting;

    // Snapshotted at the first main-scene bind and locked for the frame. A shadow-pass snapshot is provisional.
    private GameRenderSources.CameraData worldCamera;
    private volatile bool hasWorldCamera;
    private bool mainDepthSeen;
    private nint frameSceneDepthTex;

    // The callback draws into the game's own targets and must restore every pipeline state it changes.
    public Action? GBufferInjector { get; set; }

    public bool GBufferInjectionEnabled
    {
        get => gbufferInjectionEnabled;
        set
        {
            if (gbufferInjectionEnabled == value)
                return;

            gbufferInjectionEnabled = value;
            RefreshOmHookState();
        }
    }

    private bool gbufferInjectionEnabled;

    private bool gbufferPassArmed;
    private bool gbufferDoneThisFrame;

    // A group with no draws is a cached map. Drawing into it again stamps a second silhouette.
    public Action<nint>? ShadowInjector { get; set; }

    public bool ShadowInjectionEnabled
    {
        get => shadowInjectionEnabled;
        set
        {
            if (shadowInjectionEnabled == value)
                return;

            shadowInjectionEnabled = value;
            RefreshOmHookState();
        }
    }

    private bool shadowInjectionEnabled;

    public Action? ShadowFrameBoundary { get; set; }

    private bool shadowBindActive;
    private bool shadowBindSawDraw;

    public bool SuppressSelf;

    // Records the game's lighting draws of each frame for Route A to replay.
    public GameDrawCapture? LightingCapture { get; set; }

    public bool LightingCaptureEnabled
    {
        get => lightingCaptureEnabled;
        set
        {
            if (lightingCaptureEnabled == value)
                return;

            lightingCaptureEnabled = value;
            RefreshOmHookState();
        }
    }

    private bool lightingCaptureEnabled;
    private bool lightingPrewarmChecked;
    private bool lightingPrewarmFaulted;
    private Action? OnLightingPrewarm;

    internal void SetLightingPrewarm(Action? prewarm)
    {
        if (lightingPrewarmFaulted)
            prewarm = null;
        if (OnLightingPrewarm == prewarm)
            return;

        OnLightingPrewarm = prewarm;
        RefreshOmHookState();
    }

    internal bool ShadowProbeCapturing => shadowProbe is { Armed: true };

    internal bool HasAuxiliaryWork => state != 0 || ShadowProbeCapturing || lightingCaptureEnabled || gbufferInjectionEnabled
        || shadowInjectionEnabled || opaqueDepthEnabled || InjectOrdinal != 0 || OpaqueDepthBind != 0 || WaterDepthBind != 0
        || Capture is { FullCaptureArmed: true } or { WriteLogArmed: true };

    public bool IsInjecting => injecting;

    public CameraConstantCapture? Capture;

    public bool InjectionEnabled { get; private set; }

    public Func<nint, bool>? Injector { get; set; }

    // Copies the scene depth before the water and translucent passes write into it. Returns false when it could not.
    public Func<nint, bool>? OpaqueDepthSnapshotter { get; set; }

    public bool OpaqueDepthEnabled
    {
        get => opaqueDepthEnabled;
        set
        {
            if (opaqueDepthEnabled == value)
                return;

            opaqueDepthEnabled = value;
            RefreshOmHookState();
        }
    }

    private bool opaqueDepthEnabled;

    // Set when the snapshot threw. It stays off until the renderer is rebuilt.
    public bool OpaqueDepthFaulted { get; private set; }

    // 0 takes the snapshot as each G-buffer bind ends, the last one of the frame winning. A positive value takes it as
    // that bind index ends instead, counted like the rtlog.
    public int OpaqueDepthBind { get; set; }

    private bool opaqueDepthThisFrame;
    private bool opaqueDepthLastFrame;
    private int opaqueDepthAtBind = -1;
    private int opaqueDepthAtBindLastFrame = -1;

    // Draws into the G-buffer once per frame, right after the opaque snapshot of a G-buffer bind: meshes drawn above
    // everything, then game-lit decals.
    public Action<nint>? GBufferEndInjector { get; set; }

    // Hands the game's ambient occlusion passes our merged depth and normals. Null when nothing asks for it.
    public GameAoMerge? AoMerge { get; set; }

    // Draws Draw3D's lights into the game's light textures, as its first lit composite draw is about to run.
    public Action<nint>? LightInjector { get; set; }

    internal delegate void GameDrawObserver(nint context, in GameDrawCapture.DrawArgs args);

    // Each game draw of the G-buffer pass, once it ran, its state still bound: Draw3D lights' shadows redraw it.
    internal GameDrawObserver? GBufferDrawObserver { get; set; }

    // Set while the game's bound targets are its G-buffer over the scene depth.
    private bool inGBufferBind;

    // Copies G-buffer targets as each G-buffer bind ends, right after the opaque snapshot. The last one of the frame wins.
    public Func<nint, bool>? GBufferSnapshotter { get; set; }

    private bool gbufferEndDoneThisFrame;

    // The water surface's depth: the scene depth as the water pass ends. Whatever the game draws over the water after
    // that (an emote prop in the hand) is nearer than this copy, and must occlude what is under the water.
    public Func<nint, bool>? WaterDepthSnapshotter { get; set; }

    // 0 takes it as the first single-target bind after the opaque snapshot whose draws write the depth ends. A
    // positive value takes it as that bind index ends, counted like the rtlog.
    public int WaterDepthBind { get; set; }

    private bool waterDepthThisFrame;
    private bool waterDepthLastFrame;
    private int waterDepthAtBind = -1;
    private int waterDepthAtBindLastFrame = -1;
    private bool boundBindWritesDepth;
    private readonly Dictionary<nint, bool> depthStencilWrites = new();

    // Game binds this frame, the index of the bind currently applied.
    private int frameBindIndex = -1;
    private bool boundMainDepth;
    private uint boundTargets;

    private DepthWriteCensus? census;
    private bool censusPending;

    // Still readable at present time, with the game's native UI drawn into it.
    public nint PresentBuffer => presentBuffer;

    public bool PreUiCallbackSucceeded => acceptedLastFrame;

    public int PresentBufferBindsLastFrame => presentBufferBindsLastFrame;

    internal enum InjectRule : byte
    {
        None = 0,
        // The first present-buffer bind carrying a depth-stencil: the world-space UI pass.
        FirstDepthBind = 1,
        LastBind = 2,
        ForcedOrdinal = 3,
    }

    public string InjectionDescription => injectedByLastFrame == InjectRule.None
        ? $"not injected ({presentBufferBindsLastFrame} present-buffer binds)"
        : $"{(acceptedLastFrame ? string.Empty : "rejected ")}{injectedByLastFrame} at bind {injectedAtBindLastFrame} of {presentBufferBindsLastFrame}";

    // 0 places the layer automatically. The pass count changes with the upscaler, glare, dynamic resolution and group pose.
    public int InjectOrdinal { get; set; }

    // At present time the frame has just ended: the flag latched at the boundary answers for it.
    public bool HasOpaqueDepth(bool afterFrameBoundary) => afterFrameBoundary ? opaqueDepthLastFrame : opaqueDepthThisFrame;

    public bool HasWaterDepth(bool afterFrameBoundary) => afterFrameBoundary ? waterDepthLastFrame : waterDepthThisFrame;

    public string WaterDepthDescription => !opaqueDepthEnabled || WaterDepthSnapshotter == null
        ? "off"
        : waterDepthLastFrame
            ? $"taken as bind {waterDepthAtBindLastFrame} ended ({(WaterDepthBind > 0 ? "forced bind" : "first depth-writing single-target bind after the opaque snapshot")})"
            : "not taken last frame";

    public string OpaqueDepthDescription => !opaqueDepthEnabled
        ? "off"
        : opaqueDepthLastFrame
            ? $"taken as bind {opaqueDepthAtBindLastFrame} ended ({(OpaqueDepthBind > 0 ? "forced bind" : "last G-buffer bind")})"
            : "not taken last frame";

    public bool TryGetWorldCamera(out GameRenderSources.CameraData camera)
    {
        camera = worldCamera;
        return hasWorldCamera;
    }

    public bool Installed => omHook != null;

    public bool Install(RenderDevice device)
    {
        if (omHook != null)
            return true;

        var ctx = device.Context;
        if (ctx == null)
            return false;

        gameContext = (nint)ctx;
        this.device = device;
        var vtable = *(void***)ctx;

        try
        {
            omDetour = OmDetour;
            omHook = new NoireHook<OmSetRenderTargetsFn>((nint)vtable[SlotOmSetRenderTargets], omDetour, DeviceHookOptions("Draw3D.OMSetRenderTargets"));
            drawIndexedDetour = DrawIndexedDetour;
            drawIndexedHook = new NoireHook<DrawIndexedFn>((nint)vtable[SlotDrawIndexed], drawIndexedDetour, DeviceHookOptions("Draw3D.DrawIndexed"));
            drawDetour = DrawDetour;
            drawHook = new NoireHook<DrawFn>((nint)vtable[SlotDraw], drawDetour, DeviceHookOptions("Draw3D.Draw"));
            drawIndexedInstancedDetour = DrawIndexedInstancedDetour;
            drawIndexedInstancedHook = new NoireHook<DrawIndexedInstancedFn>((nint)vtable[SlotDrawIndexedInstanced], drawIndexedInstancedDetour, DeviceHookOptions("Draw3D.DrawIndexedInstanced"));
            drawInstancedDetour = DrawInstancedDetour;
            drawInstancedHook = new NoireHook<DrawInstancedFn>((nint)vtable[SlotDrawInstanced], drawInstancedDetour, DeviceHookOptions("Draw3D.DrawInstanced"));
            rsSetViewportsDetour = RsSetViewportsDetour;
            rsSetViewportsHook = new NoireHook<RsSetViewportsFn>((nint)vtable[SlotRsSetViewports], rsSetViewportsDetour, DeviceHookOptions("Draw3D.RSSetViewports"));
            clearRtvDetour = ClearRenderTargetViewDetour;
            clearRtvHook = new NoireHook<ClearRenderTargetViewFn>((nint)vtable[SlotClearRenderTargetView], clearRtvDetour, DeviceHookOptions("Draw3D.ClearRenderTargetView"));
            clearDsvDetour = ClearDepthStencilViewDetour;
            clearDsvHook = new NoireHook<ClearDepthStencilViewFn>((nint)vtable[SlotClearDepthStencilView], clearDsvDetour, DeviceHookOptions("Draw3D.ClearDepthStencilView"));
            copyResourceDetour = CopyResourceDetour;
            copyResourceHook = new NoireHook<CopyResourceFn>((nint)vtable[SlotCopyResource], copyResourceDetour, DeviceHookOptions("Draw3D.CopyResource"));
            copyRegionDetour = CopySubresourceRegionDetour;
            copyRegionHook = new NoireHook<CopySubresourceRegionFn>((nint)vtable[SlotCopySubresourceRegion], copyRegionDetour, DeviceHookOptions("Draw3D.CopySubresourceRegion"));
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, "Draw3D: failed to install the render-thread hook (pre-UI features unavailable).", "[Draw3D] ");
            Dispose();
            return false;
        }

        NoireLogger.LogInfo("Draw3D: render-thread hook installed (disabled until armed/enabled).", "[Draw3D] ");
        return true;
    }

    public void SetInjection(bool enabled)
    {
        InjectionEnabled = enabled;
        RefreshOmHookState();
    }

    public bool ArmShadowProbe(Func<string> onSummary, Action<string?>? complete = null, CancellationToken cancellationToken = default)
    {
        if (omHook == null)
            return false;

        onShadowProbeSummary = onSummary;
        shadowProbe ??= new ShadowProbe();
        return shadowProbe.Arm(complete == null ? null : new Draw3DReportRequest(complete, cancellationToken));
    }

    public void CancelShadowProbe(string reason)
    {
        if (shadowProbe?.Cancel() != true)
            return;

        try
        {
            RefreshOmHookState();
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, "Draw3D: could not restore the hook state after the shadow probe.", "[Draw3D] ");
        }

        NoireLogger.LogInfo($"Draw3D shadow probe cancelled: {reason}.", "[Draw3D] ");
    }

    public bool TryArmBindReport(Action<string?> complete, CancellationToken cancellationToken)
    {
        lock (bindArmGate)
        {
            if (omHook == null || state != 0 || bindReport != null || cancellationToken.IsCancellationRequested)
                return false;

            bindReport = new Draw3DReportRequest(complete, cancellationToken);
            ArmCaptureCore();
            return true;
        }
    }

    public void ArmCapture()
    {
        lock (bindArmGate)
        {
            if (omHook != null && bindReport == null)
                ArmCaptureCore();
        }
    }

    private void ArmCaptureCore()
    {
        bindCount = 0;
        multiBindCount = 0;
        warmupLeft = CaptureWarmupFrames;
        dumpFrom = -1;
        dumpCount = 0;
        state = 1;
        RefreshOmHookState();
    }

    // Runs with a bind capture so the census and the rtlog share bind indices.
    public void ArmDepthCensus()
    {
        lock (bindArmGate)
        {
            if (omHook == null || bindReport != null)
                return;

            ArmCaptureCore();
            census ??= new DepthWriteCensus();
            censusPending = true;
        }
    }

    public void ArmFrameDump(int from, int count, string folder)
    {
        lock (bindArmGate)
        {
            if (omHook == null || bindReport != null)
                return;

            ArmCaptureCore();
            dumpFrom = Math.Max(0, from);
            dumpCount = Math.Clamp(count, 1, MaxFrameDumps);
            dumpStride = 0;
            dumpsWritten = 0;
            dumpFolder = folder;
        }
    }

    public int ArmFrameSweep(int count, string folder)
    {
        lock (bindArmGate)
        {
            if (omHook == null || bindReport != null)
                return 0;

            ArmFrameDump(0, count, folder);

            const int AssumedFrameBinds = 128;
            var length = lastFrameBindCount > 0 ? lastFrameBindCount : AssumedFrameBinds;
            dumpStride = Math.Max(1, length / dumpCount);
            return dumpStride;
        }
    }

    // Runs before the game's new bind is applied, the only moment the previous target's contents are final.
    private void DumpFinishedBind()
    {
        var finished = bindCount - 1;
        if (dumpFrom < 0 || finished < 0 || dumpsWritten >= dumpCount)
            return;

        var wanted = dumpStride > 0
            ? finished % dumpStride == 0
            : finished >= dumpFrom && finished < dumpFrom + dumpCount;

        if (!wanted)
            return;

        var resource = binds[finished].Rtv0Resource;
        if (resource == 0 || device is not { } dev)
            return;

        dumpsWritten++;

        try
        {
            var path = System.IO.Path.Combine(dumpFolder, $"frame_bind{finished:D3}.bmp");
            var note = GBufferProbe.Dump(dev, resource, path);
            NoireLogger.LogInfo($"[FrameDump] bind {finished}: {note}", "[Draw3D] ");

            // The light volumes' stencil mark only exists between the geometry and lighting passes.
            if (GameRenderSources.TryGetDepthTexture(out var depth) && depth.Texture != 0)
            {
                var stencilPath = System.IO.Path.Combine(dumpFolder, $"frame_bind{finished:D3}_stencil.bmp");
                NoireLogger.LogInfo($"[FrameDump] bind {finished}: {GBufferProbe.DumpStencil(dev, depth.Texture, stencilPath)}", "[Draw3D] ");
            }
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, $"Draw3D: frame dump of bind {finished} failed.", "[Draw3D] ");
        }
    }

    public void OnPresent(nint backbufferTexture)
    {
        if (LightingCapture != null)
            LightingCapture.FrameStamp++;

        Capture?.OnFrameBoundary();
        if (shadowProbe is { } probe)
        {
            var summary = probe.Armed
                ? $"native shadow injection {(shadowInjectionEnabled ? "enabled" : "off")}; {onShadowProbeSummary?.Invoke() ?? "no caster queue"}"
                : null;
            var receivers = probe.Armed && LightingCapture is { } capture
                ? capture.RecordsFor(afterFrameBoundary: true) : default;
            if (probe.OnFrameBoundary(summary, receivers))
                RefreshOmHookState();
        }

        if (shadowInjectionEnabled)
            ShadowFrameBoundary?.Invoke();

        FinishPresentTargets(backbufferTexture);
        hasWorldCamera = false;
        mainDepthSeen = false;

        lightingPrewarmChecked = false;
        gbufferPassArmed = false;
        gbufferDoneThisFrame = false;
        gbufferEndDoneThisFrame = false;
        shadowBindActive = false;
        shadowBindSawDraw = false;
        frameSceneDepthTex = GameRenderSources.TryGetDepthTexture(out var sceneDepth) ? sceneDepth.Texture : 0;

        opaqueDepthLastFrame = opaqueDepthThisFrame;
        opaqueDepthAtBindLastFrame = opaqueDepthAtBind;
        opaqueDepthThisFrame = false;
        opaqueDepthAtBind = -1;
        waterDepthLastFrame = waterDepthThisFrame;
        waterDepthAtBindLastFrame = waterDepthAtBind;
        waterDepthThisFrame = false;
        waterDepthAtBind = -1;
        frameBindIndex = -1;
        boundMainDepth = false;
        boundTargets = 0;
        boundBindWritesDepth = false;

        if (bindReport?.Cancellation.IsCancellationRequested == true)
        {
            FinishBindReport();
            RefreshOmHookState();
        }

        switch (state)
        {
            case 1:
                if (--warmupLeft <= 0)
                {
                    bindCount = 0;
                    multiBindCount = 0;
                    drawCounter = 0;
                    state = 2;
                    if (censusPending)
                    {
                        censusPending = false;
                        census?.Begin();
                    }

                    RefreshOmHookState();
                }

                break;
            case 2:
                string? report = null;
                try
                {
                    report = Flush();
                    if (census is { Active: true } finished)
                        NoireLogger.LogInfo(finished.Finish(), "[Draw3D] ");
                }
                finally
                {
                    FinishBindReport(report);
                    RefreshOmHookState();
                }

                break;
        }
    }

    private bool NeedsNativeOmHook => InjectionEnabled || state == 2 || shadowInjectionEnabled || opaqueDepthEnabled || lightingCaptureEnabled;

    private bool NeedsNativeDrawHooks => state == 2 || GBufferInjectionEnabled || shadowInjectionEnabled || lightingCaptureEnabled || (Capture?.WantsDrawSignal ?? false);

    private bool IsGameWork(nint context) => !injecting && !SuppressSelf && context == gameContext;

    private void RefreshOmHookState()
    {
        var probingShadows = shadowProbe is { Armed: true };
        var wanted = NeedsNativeOmHook || probingShadows || (!lightingPrewarmFaulted && OnLightingPrewarm != null);
        if (omHook != null && omHook.IsEnabled != wanted)
            omHook.SetEnabled(wanted);

        rsSetViewportsHook?.SetEnabled(shadowInjectionEnabled || probingShadows);
        clearRtvHook?.SetEnabled(lightingCaptureEnabled);
        clearDsvHook?.SetEnabled(lightingCaptureEnabled);
        copyResourceHook?.SetEnabled(lightingCaptureEnabled);
        copyRegionHook?.SetEnabled(lightingCaptureEnabled);

        // Route A draws its G-buffer with the camera this capture keeps.
        Capture?.SetActive(InjectionEnabled || lightingCaptureEnabled);
        RefreshDrawHookState();
    }

    private void RefreshDrawHookState()
        => SetDrawHooksEnabled(NeedsNativeDrawHooks || shadowProbe is { Armed: true });

    private void SetDrawHooksEnabled(bool enabled)
    {
        drawIndexedHook?.SetEnabled(enabled);
        drawHook?.SetEnabled(enabled);
        drawIndexedInstancedHook?.SetEnabled(enabled);
        drawInstancedHook?.SetEnabled(enabled);
    }

    private void RememberBackbuffer(nint texture)
    {
        if (texture == 0)
            return;

        for (var i = 0; i < knownBackbufferCount; i++)
        {
            if (knownBackbuffers[i] == texture)
                return;
        }

        // A swapchain can be recreated without a resize notification.
        if (knownBackbufferCount == knownBackbuffers.Length)
        {
            Array.Copy(knownBackbuffers, 1, knownBackbuffers, 0, knownBackbuffers.Length - 1);
            knownBackbufferCount--;
        }

        knownBackbuffers[knownBackbufferCount++] = texture;
    }

    private bool IsBackbuffer(nint resource)
    {
        for (var i = 0; i < knownBackbufferCount; i++)
        {
            if (knownBackbuffers[i] == resource)
                return true;
        }

        return false;
    }

    private bool Counting(nint context) => state == 2 && !SuppressSelf && !injecting && context == gameContext;

    private void OmDetour(nint context, uint numViews, nint ppRtvs, nint pDsv)
    {
        // Scene submissions can arrive after Present but before the next G-buffer bind.
        if (!lightingCaptureEnabled && !lightingPrewarmChecked && !lightingPrewarmFaulted && OnLightingPrewarm is { } prewarm
            && numViews >= GBufferMinTargets && pDsv != 0 && IsGameWork(context) && IsMainSceneDepth(pDsv))
        {
            lightingPrewarmChecked = true;
            try
            {
                prewarm();
            }
            catch (Exception ex)
            {
                lightingPrewarmFaulted = true;
                NoireLogger.LogError(ex, "Draw3D: game-light capture could not prewarm at the G-buffer bind.", "[Draw3D] ");
            }
        }

        // Observation alone must not arm scene passes.
        if (!NeedsNativeOmHook)
        {
            var probeOnly = shadowProbe is { Armed: true } observer && IsGameWork(context) ? observer : null;
            if (probeOnly is { HasGroup: true })
                RecordShadowGroup(probeOnly, context, "target change", injectionEligible: false);

            omHook!.Original(context, numViews, ppRtvs, pDsv);
            if (probeOnly != null)
            {
                var depth = numViews == 0 || ppRtvs == 0 || *(nint*)ppRtvs == 0 ? pDsv : 0;
                ObserveShadowProbeTargets(probeOnly, depth);
            }

            return;
        }

        // Before anything is drawn into the new targets, ours included: lighting draws that read one keep it as read.
        if (lightingCaptureEnabled && context == gameContext && LightingCapture is { } reading)
            reading.OnGameTargets((ID3D11DeviceContext*)context, numViews, ppRtvs, pDsv);

        if (state == 2 && dumpFrom >= 0 && !injecting && !SuppressSelf && context == gameContext)
            DumpFinishedBind();

        // The shadow group's state stays bound until Original applies the new targets.
        FinishShadowGroup(context, "target change");

        // The bound bind's draws are final until Original applies the new targets.
        if (!injecting && !SuppressSelf && context == gameContext && boundMainDepth)
            OnMainDepthBindEnding();

        if (!injecting && context == gameContext)
        {
            shadowBindActive = false;
            shadowBindSawDraw = false;
        }

        omHook!.Original(context, numViews, ppRtvs, pDsv);

        if (injecting || SuppressSelf || context != gameContext)
            return;

        inGBufferBind = numViews >= GBufferMinTargets && pDsv != 0 && IsMainSceneDepth(pDsv);

        var rtv0 = ResolveRtv0Resource(numViews, ppRtvs);

        frameBindIndex++;
        boundMainDepth = (opaqueDepthEnabled || state == 2) && pDsv != 0 && IsMainSceneDepth(pDsv);
        boundTargets = numViews;
        boundBindWritesDepth = false;

        if (shadowProbe is { Armed: true } probe)
        {
            var depth = rtv0 == 0 ? pDsv : 0;
            ObserveShadowProbeTargets(probe, depth);
        }

        shadowBindActive = shadowInjectionEnabled && rtv0 == 0 && pDsv != 0 && !IsMainSceneDepth(pDsv);

        // First bind only. Transparency, water and post-fx re-bind scene depth with a newer camera.
        if (InjectionEnabled && !mainDepthSeen && pDsv != 0 && rtv0 != 0 && !IsBackbuffer(rtv0))
        {
            if (IsMainSceneDepth(pDsv) && GameRenderSources.TryGetCamera(out var mainSnap))
            {
                worldCamera = mainSnap;
                hasWorldCamera = true;
                mainDepthSeen = true;

                // The game uploads its camera block between this bind and the pass's first draw.
                Capture?.OnMainPassBind();
            }
            else if (!hasWorldCamera && GameRenderSources.TryGetCamera(out var provisionalSnap))
            {
                worldCamera = provisionalSnap;
                hasWorldCamera = true;
            }
        }

        // Post-process passes bind multiple targets too, never with the scene's depth-stencil.
        if (GBufferInjectionEnabled && !gbufferDoneThisFrame && numViews >= GBufferMinTargets && pDsv != 0 && IsMainSceneDepth(pDsv))
            gbufferPassArmed = true;

        if (lightingCaptureEnabled && LightingCapture != null && numViews >= GBufferMinTargets && pDsv != 0 && IsMainSceneDepth(pDsv))
            LightingCapture.OnGBufferBind(numViews, ppRtvs, pDsv);

        if (state == 2 && bindCount < MaxBinds)
            Record(numViews, rtv0, pDsv, ppRtvs);

        ObservePresentTarget(rtv0, pDsv);
    }

    // Swapchain recreation invalidates every borrowed resource identity and learned bind ordinal.
    internal void ResetPresentTargets()
    {
        knownBackbufferCount = 0;
        candidatePresentBuffer = 0;
        FinishPresentTargets(0);
    }

    internal void FinishPresentTargets(nint backbufferTexture)
    {
        RememberBackbuffer(backbufferTexture);
        // A bind ordinal and the UI snapshot only apply to the texture they came from.
        var sameTarget = candidatePresentBuffer != 0 && candidatePresentBuffer == presentBuffer;
        presentBuffer = candidatePresentBuffer;
        candidatePresentBuffer = 0;
        lastNonBackbufferRtv = 0;
        presentBufferBindsLastFrame = sameTarget ? presentBufferBinds : 0;
        presentBufferBinds = 0;
        sawDepthBindLastFrame = sameTarget && sawDepthBindThisFrame;
        sawDepthBindThisFrame = false;
        injectedByLastFrame = sameTarget && attemptedThisFrame ? injectedBy : InjectRule.None;
        injectedAtBindLastFrame = sameTarget && attemptedThisFrame ? injectedAtBind : 0;
        acceptedLastFrame = sameTarget && acceptedThisFrame;
        attemptedThisFrame = false;
        acceptedThisFrame = false;
        injectedBy = InjectRule.None;
        injectedAtBind = 0;
    }

    internal void ObservePresentTarget(nint rtv0, nint pDsv)
    {
        // The present-composition buffer is the RTV bound right before a swapchain backbuffer bind.
        if (rtv0 != 0)
        {
            if (IsBackbuffer(rtv0))
            {
                if (lastNonBackbufferRtv != 0)
                    candidatePresentBuffer = lastNonBackbufferRtv;
            }
            else
            {
                lastNonBackbufferRtv = rtv0;
            }
        }

        if (InjectionEnabled && presentBuffer != 0 && rtv0 == presentBuffer && Injector != null)
        {
            presentBufferBinds++;

            // The first depth-bearing present-buffer bind starts the world-space UI. Without one, the last bind is used.
            var rule = InjectRule.None;
            if (!attemptedThisFrame)
            {
                if (InjectOrdinal > 0)
                {
                    if (presentBufferBinds == InjectOrdinal)
                        rule = InjectRule.ForcedOrdinal;
                }
                else if (pDsv != 0)
                {
                    rule = InjectRule.FirstDepthBind;
                }
                else if (!sawDepthBindLastFrame && presentBufferBindsLastFrame > 0 && presentBufferBinds == presentBufferBindsLastFrame)
                {
                    rule = InjectRule.LastBind;
                }
            }

            if (pDsv != 0)
                sawDepthBindThisFrame = true;

            if (rule != InjectRule.None)
            {
                // Do not retry a rejected callback on a later bind, after UI has already drawn.
                attemptedThisFrame = true;
                injectedBy = rule;
                injectedAtBind = presentBufferBinds;
                injecting = true;
                try
                {
                    acceptedThisFrame = Injector(presentBuffer);
                }
                catch (Exception ex)
                {
                    NoireLogger.LogError(ex, "Draw3D: native-UI injection callback threw.", "[Draw3D] ");
                }
                finally
                {
                    injecting = false;
                }
            }
        }
    }

    private void OnMainDepthBindEnding()
    {
        ownWork++;
        try
        {
            OnMainDepthBindEndingCore();
        }
        finally
        {
            ownWork--;
        }
    }

    private void OnMainDepthBindEndingCore()
    {
        if (opaqueDepthEnabled && OpaqueDepthSnapshotter is { } snapshotter
            && (OpaqueDepthBind > 0 ? frameBindIndex == OpaqueDepthBind : boundTargets >= GBufferMinTargets))
        {
            try
            {
                if (snapshotter(frameSceneDepthTex))
                {
                    opaqueDepthThisFrame = true;
                    opaqueDepthAtBind = frameBindIndex;
                    census?.MarkSnapshot(frameBindIndex);

                    if (GBufferSnapshotter is { } gbufferSnapshotter)
                    {
                        try
                        {
                            gbufferSnapshotter(gameContext);
                        }
                        catch (Exception ex)
                        {
                            NoireLogger.LogError(ex, "Draw3D: copying the G-buffer threw - game-lit decals fall back to their own light.", "[Draw3D] ");
                            GBufferSnapshotter = null;
                        }
                    }

                    if (!gbufferEndDoneThisFrame && GBufferEndInjector is { } endInjector)
                    {
                        gbufferEndDoneThisFrame = true;
                        injecting = true;
                        try
                        {
                            endInjector(gameContext);
                        }
                        catch (Exception ex)
                        {
                            NoireLogger.LogError(ex, "Draw3D: drawing into the G-buffer as it ends threw - meshes drawn above everything and game-lit decals stop for this session.", "[Draw3D] ");
                            GBufferEndInjector = null;
                        }
                        finally
                        {
                            injecting = false;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "Draw3D: the opaque-depth snapshot threw - translucent surfaces occlude again.", "[Draw3D] ");
                OpaqueDepthFaulted = true;
                OpaqueDepthEnabled = false;
            }
        }
        else if (opaqueDepthEnabled && opaqueDepthThisFrame && !waterDepthThisFrame && WaterDepthSnapshotter is { } waterSnapshotter
            && (WaterDepthBind > 0 ? frameBindIndex == WaterDepthBind : boundTargets == 1 && boundBindWritesDepth))
        {
            try
            {
                if (waterSnapshotter(frameSceneDepthTex))
                {
                    waterDepthThisFrame = true;
                    waterDepthAtBind = frameBindIndex;
                    census?.MarkWaterSnapshot(frameBindIndex);
                }
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "Draw3D: the water-depth snapshot threw - what is drawn over water no longer occludes what is under it.", "[Draw3D] ");
                WaterDepthSnapshotter = null;
            }
        }

        if (state == 2 && census is { Active: true } active && device != null && bindCount > 0 && bindCount - 1 == frameBindIndex)
        {
            var b = binds[bindCount - 1];
            active.OnBindFinished(device, frameSceneDepthTex, frameBindIndex, b.NumViews, b.Format, b.Width, b.Height, drawCounter - b.DrawCount);
        }
    }

    // The camera commit runs first. Injected geometry uses the committed camera.
    private void OnDraw(nint context)
    {
        if (shadowProbe is { Armed: true } probe)
        {
            if (IsGameWork(context))
                probe.OnGameDraw();
            if (!NeedsNativeDrawHooks)
                return;
        }

        Capture?.OnGameDraw(context);

        // Looking for the water pass: the first single-target bind after the opaque snapshot whose draws write depth.
        // Asked once per bind; the answer for a depth-stencil state is remembered, so the query is a lookup.
        if (boundMainDepth && boundTargets == 1 && !boundBindWritesDepth && opaqueDepthThisFrame && !waterDepthThisFrame
            && WaterDepthSnapshotter != null && WaterDepthBind == 0 && !injecting && !SuppressSelf && context == gameContext)
            boundBindWritesDepth = BoundDepthStencilWrites((ID3D11DeviceContext*)context);

        if (shadowBindActive && !injecting && !SuppressSelf && context == gameContext)
            shadowBindSawDraw = true;

        if (!gbufferPassArmed || GBufferInjector is not { } injector)
            return;

        // Disarmed before the call. A throwing callback is not retried on every remaining draw.
        gbufferPassArmed = false;
        gbufferDoneThisFrame = true;

        injecting = true;
        try
        {
            injector();
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, "Draw3D: G-buffer injection callback threw - injection disabled for safety.", "[Draw3D] ");
            GBufferInjectionEnabled = false;
        }
        finally
        {
            injecting = false;
        }
    }

    // An atlas shadow map renders each slice as its own viewport group with its own constants.
    private void FinishShadowGroup(nint context, string boundary)
    {
        if (!IsGameWork(context))
            return;

        var eligible = shadowBindActive && shadowBindSawDraw && shadowInjectionEnabled && ShadowInjector != null;
        if (shadowProbe is { HasGroup: true } probe)
            RecordShadowGroup(probe, context, boundary, eligible);

        if (!eligible || ShadowInjector is not { } shadowInjector)
            return;

        shadowBindSawDraw = false;

        injecting = true;
        try
        {
            shadowInjector(context);
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, "Draw3D: shadow injection callback threw - shadow casting disabled for safety.", "[Draw3D] ");
            ShadowInjectionEnabled = false;
        }
        finally
        {
            injecting = false;
        }
    }

    private void ObserveShadowProbeTargets(ShadowProbe probe, nint depth)
    {
        var mainSceneDepth = IsMainSceneDepth(depth);
        probe.OnTargetsBound(depth, mainSceneDepth);
        if (depth == 0 || mainSceneDepth)
            return;

        try
        {
            probe.OnDepthTarget((ID3D11DepthStencilView*)depth);
        }
        catch (Exception ex)
        {
            probe.OnFault(ex);
        }
    }

    private void RecordShadowGroup(ShadowProbe probe, nint context, string boundary, bool injectionEligible)
    {
        ownWork++;
        try
        {
            probe.OnGroupEnd((ID3D11DeviceContext*)context, boundary, injectionEligible);
        }
        catch (Exception ex)
        {
            probe.OnFault(ex);
        }
        finally
        {
            ownWork--;
        }
    }

    private void RsSetViewportsDetour(nint context, uint numViewports, nint pViewports)
    {
        FinishShadowGroup(context, "viewport change");

        rsSetViewportsHook!.Original(context, numViewports, pViewports);
    }

    private bool BoundDepthStencilWrites(ID3D11DeviceContext* context)
    {
        ID3D11DepthStencilState* state = null;
        uint stencilRef;
        context->OMGetDepthStencilState(&state, &stencilRef);
        if (state == null)
            return true; // the default state writes depth

        try
        {
            if (depthStencilWrites.TryGetValue((nint)state, out var writes))
                return writes;

            D3D11_DEPTH_STENCIL_DESC desc;
            state->GetDesc(&desc);
            writes = desc.DepthEnable != 0 && desc.DepthWriteMask == D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL;
            if (depthStencilWrites.Count < 256)
                depthStencilWrites[(nint)state] = writes;
            return writes;
        }
        finally
        {
            state->Release();
        }
    }

    private void DrawIndexedDetour(nint context, uint indexCount, uint startIndex, int baseVertex)
    {
        if (Counting(context))
            drawCounter++;
        OnDraw(context);
        var swapped = false;
        var args = new GameDrawCapture.DrawArgs { Kind = GameDrawCapture.DrawKind.DrawIndexed, Count = indexCount, Start = startIndex, BaseVertex = baseVertex };
        if (lightingCaptureEnabled)
        {
            CaptureLighting(context, in args);
            LightsBeforeDraw(context);
            swapped = AoBeforeDraw(context, in args);
        }

        drawIndexedHook!.Original(context, indexCount, startIndex, baseVertex);
        if (swapped)
            AoMerge!.AfterDraw((ID3D11DeviceContext*)context);
        if (inGBufferBind)
            ObserveGBufferDraw(context, in args);
    }

    private void DrawDetour(nint context, uint vertexCount, uint startVertex)
    {
        if (Counting(context))
            drawCounter++;
        OnDraw(context);
        var swapped = false;
        var args = new GameDrawCapture.DrawArgs { Kind = GameDrawCapture.DrawKind.Draw, Count = vertexCount, Start = startVertex };
        if (lightingCaptureEnabled)
        {
            CaptureLighting(context, in args);
            LightsBeforeDraw(context);
            swapped = AoBeforeDraw(context, in args);
        }

        drawHook!.Original(context, vertexCount, startVertex);
        if (swapped)
            AoMerge!.AfterDraw((ID3D11DeviceContext*)context);
        if (inGBufferBind)
            ObserveGBufferDraw(context, in args);
    }

    private void DrawIndexedInstancedDetour(nint context, uint indexCountPerInstance, uint instanceCount, uint startIndex, int baseVertex, uint startInstance)
    {
        if (Counting(context))
            drawCounter++;
        OnDraw(context);
        var swapped = false;
        var args = new GameDrawCapture.DrawArgs { Kind = GameDrawCapture.DrawKind.DrawIndexedInstanced, Count = indexCountPerInstance, Instances = instanceCount, Start = startIndex, BaseVertex = baseVertex, StartInstance = startInstance };
        if (lightingCaptureEnabled)
        {
            CaptureLighting(context, in args);
            LightsBeforeDraw(context);
            swapped = AoBeforeDraw(context, in args);
        }

        drawIndexedInstancedHook!.Original(context, indexCountPerInstance, instanceCount, startIndex, baseVertex, startInstance);
        if (swapped)
            AoMerge!.AfterDraw((ID3D11DeviceContext*)context);
        if (inGBufferBind)
            ObserveGBufferDraw(context, in args);
    }

    private void DrawInstancedDetour(nint context, uint vertexCountPerInstance, uint instanceCount, uint startVertex, uint startInstance)
    {
        if (Counting(context))
            drawCounter++;
        OnDraw(context);
        var swapped = false;
        var args = new GameDrawCapture.DrawArgs { Kind = GameDrawCapture.DrawKind.DrawInstanced, Count = vertexCountPerInstance, Instances = instanceCount, Start = startVertex, StartInstance = startInstance };
        if (lightingCaptureEnabled)
        {
            CaptureLighting(context, in args);
            LightsBeforeDraw(context);
            swapped = AoBeforeDraw(context, in args);
        }

        drawInstancedHook!.Original(context, vertexCountPerInstance, instanceCount, startVertex, startInstance);
        if (swapped)
            AoMerge!.AfterDraw((ID3D11DeviceContext*)context);
        if (inGBufferBind)
            ObserveGBufferDraw(context, in args);
    }

    private void ObserveGBufferDraw(nint context, in GameDrawCapture.DrawArgs args)
    {
        if (!IsGameWork(context) || GBufferDrawObserver is not { } observer
            || (shadowProbe is { Armed: true } && !NeedsNativeDrawHooks))
            return;

        injecting = true;
        try
        {
            observer(context, in args);
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, "Draw3D: redrawing the game's geometry into a light's shadow threw - Draw3D lights stop shadowing the game for this session.", "[Draw3D] ");
            GBufferDrawObserver = null;
        }
        finally
        {
            injecting = false;
        }
    }

    private void LightsBeforeDraw(nint context)
    {
        if (injecting || SuppressSelf || context != gameContext || LightInjector is not { } lights || LightingCapture is not { IsLitCompositeDraw: true })
            return;

        injecting = true;
        try
        {
            lights(context);
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, "Draw3D: drawing Draw3D's lights into the game's frame threw - they stop for this session.", "[Draw3D] ");
            LightInjector = null;
        }
        finally
        {
            injecting = false;
        }
    }

    // Our own draws inside run past every hook.
    private bool AoBeforeDraw(nint context, in GameDrawCapture.DrawArgs args)
    {
        if (injecting || SuppressSelf || context != gameContext || AoMerge is not { } merge || LightingCapture is not { } capture)
            return false;

        injecting = true;
        try
        {
            return merge.BeforeDraw((ID3D11DeviceContext*)context, in args, capture.OcclusionResource, capture.FrameStamp);
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, "Draw3D: handing the game's occlusion our objects threw - replayed objects lose the game's occlusion for this session.", "[Draw3D] ");
            AoMerge = null;
            return false;
        }
        finally
        {
            injecting = false;
        }
    }

    private void CaptureLighting(nint context, in GameDrawCapture.DrawArgs args)
    {
        if (injecting || SuppressSelf || context != gameContext || LightingCapture is not { } capture)
            return;

        capture.OnDraw((ID3D11DeviceContext*)context, in args);
    }

    // The game copies textures between its lighting draws (its depth, its lit scene before the fog). The replay must
    // copy ours at the same point.
    private void CopyResourceDetour(nint context, nint destination, nint source)
    {
        if (lightingCaptureEnabled && context == gameContext && LightingCapture is { } reading)
            reading.OnGameWrite((ID3D11DeviceContext*)context, destination, GameDrawCapture.GameWrite.Copy, source);

        if (lightingCaptureEnabled && !injecting && !SuppressSelf && ownWork == 0 && context == gameContext && LightingCapture is { } capture)
        {
            try
            {
                capture.OnCopy(destination, source);
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "Draw3D: recording a game copy failed.", "[Draw3D] ");
            }
        }

        copyResourceHook!.Original(context, destination, source);
    }

    // A whole first subresource copied to the origin is the same copy as CopyResource.
    private void CopySubresourceRegionDetour(nint context, nint destination, uint destinationSubresource, uint x, uint y, uint z, nint source, uint sourceSubresource, nint sourceBox)
    {
        if (lightingCaptureEnabled && context == gameContext && LightingCapture is { } reading)
        {
            var whole = destinationSubresource == 0 && sourceSubresource == 0 && x == 0 && y == 0 && z == 0 && sourceBox == 0;
            reading.OnGameWrite((ID3D11DeviceContext*)context, destination, whole ? GameDrawCapture.GameWrite.Copy : GameDrawCapture.GameWrite.CopyRegion, source);
        }

        if (lightingCaptureEnabled && !injecting && !SuppressSelf && ownWork == 0 && context == gameContext && LightingCapture is { } capture
            && destinationSubresource == 0 && sourceSubresource == 0 && x == 0 && y == 0 && z == 0 && sourceBox == 0)
        {
            try
            {
                capture.OnCopy(destination, source);
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "Draw3D: recording a game copy failed.", "[Draw3D] ");
            }
        }

        copyRegionHook!.Original(context, destination, destinationSubresource, x, y, z, source, sourceSubresource, sourceBox);
    }

    private void ClearRenderTargetViewDetour(nint context, nint rtv, nint color)
    {
        if (lightingCaptureEnabled && !injecting && !SuppressSelf && context == gameContext && rtv != 0 && LightingCapture is { } capture)
        {
            try
            {
                ID3D11Resource* resource = null;
                ((ID3D11RenderTargetView*)rtv)->GetResource(&resource);
                if (resource != null)
                {
                    capture.OnGameWrite((ID3D11DeviceContext*)context, (nint)resource, GameDrawCapture.GameWrite.ClearTarget);
                    capture.OnClear((nint)resource, (float*)color);
                    resource->Release();
                }
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "Draw3D: recording a game clear failed.", "[Draw3D] ");
            }
        }

        clearRtvHook!.Original(context, rtv, color);
    }

    // Clearing a shadow map is a write to it.
    private void ClearDepthStencilViewDetour(nint context, nint dsv, uint flags, float depth, byte stencil)
    {
        if (lightingCaptureEnabled && context == gameContext && dsv != 0 && LightingCapture is { } capture)
        {
            try
            {
                ID3D11Resource* resource = null;
                ((ID3D11DepthStencilView*)dsv)->GetResource(&resource);
                if (resource != null)
                {
                    capture.OnGameWrite((ID3D11DeviceContext*)context, (nint)resource, GameDrawCapture.GameWrite.ClearDepth);
                    resource->Release();
                }
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "Draw3D: keeping a game texture before its clear failed.", "[Draw3D] ");
            }
        }

        clearDsvHook!.Original(context, dsv, flags, depth, stencil);
    }

    private nint ResolveRtv0Resource(uint numViews, nint ppRtvs)
    {
        if (numViews == 0 || ppRtvs == 0)
            return 0;

        var rtv = ((ID3D11RenderTargetView**)ppRtvs)[0];
        if (rtv == null)
            return 0;

        ID3D11Resource* resource = null;
        rtv->GetResource(&resource);
        if (resource == null)
            return 0;

        var res = (nint)resource;
        resource->Release();
        return res;
    }

    private bool IsMainSceneDepth(nint pDsv)
    {
        if (frameSceneDepthTex == 0 || pDsv == 0)
            return false;

        ID3D11Resource* resource = null;
        ((ID3D11DepthStencilView*)pDsv)->GetResource(&resource);
        if (resource == null)
            return false;

        var match = (nint)resource == frameSceneDepthTex;
        resource->Release();
        return match;
    }

    private void Record(uint numViews, nint rtv0, nint pDsv, nint ppRtvs)
    {
        uint w = 0, h = 0;
        if (rtv0 != 0 && ComPtrUtil.TryQi<ID3D11Texture2D>((IUnknown*)rtv0, out var tex))
        {
            D3D11_TEXTURE2D_DESC desc;
            tex.Get()->GetDesc(&desc);
            w = desc.Width;
            h = desc.Height;
            tex.Dispose();
        }

        var format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN;
        if (numViews > 0 && ppRtvs != 0)
        {
            var view = ((ID3D11RenderTargetView**)ppRtvs)[0];
            if (view != null)
            {
                D3D11_RENDER_TARGET_VIEW_DESC viewDesc;
                view->GetDesc(&viewDesc);
                format = viewDesc.Format;
            }
        }

        if (numViews > 1)
            RecordMultiTarget(numViews, ppRtvs);

        binds[bindCount++] = new Bind(numViews, rtv0, format, w, h, pDsv != 0, IsBackbuffer(rtv0), drawCounter);
    }

    public List<nint> GBufferTargets()
    {
        var result = new List<nint>();
        var best = -1;
        var bestTargets = 0;
        var bestWidth = 0u;
        var bestDraws = -1;

        for (var i = 0; i < multiBindCount; i++)
        {
            var at = multiBindAt[i];
            if (at + 1 >= bindCount || !binds[at].HasDsv)
                continue;

            var targets = multiBindCounts[i];
            var width = multiBindTargets[i * MaxTargetsPerBind].Width;
            var draws = binds[at + 1].DrawCount - binds[at].DrawCount;

            // Draws alone picks a two-target post-process bind. Resolution rejects the half- and quarter-resolution ones.
            if (targets < bestTargets)
                continue;

            if (targets == bestTargets)
            {
                if (width < bestWidth || (width == bestWidth && draws <= bestDraws))
                    continue;
            }

            bestTargets = targets;
            bestWidth = width;
            bestDraws = draws;
            best = i;
        }

        if (best < 0)
            return result;

        for (var t = 0; t < multiBindCounts[best]; t++)
            result.Add(multiBindTargets[(best * MaxTargetsPerBind) + t].Resource);

        return result;
    }

    private void AppendMultiTargets(StringBuilder sb)
    {
        if (multiBindCount == 0)
        {
            sb.AppendLine();
            sb.AppendLine("No multi-target binds this frame. With only one target ever bound the renderer is forward.");
            return;
        }

        sb.AppendLine();
        sb.AppendLine($"Multi-target binds ({multiBindCount}). The G-buffer is the full-resolution one followed by a burst of draws:");

        for (var i = 0; i < multiBindCount; i++)
        {
            var count = multiBindCounts[i];
            var at = multiBindAt[i];

            var following = at + 1 < bindCount ? binds[at + 1].DrawCount - binds[at].DrawCount : 0;

            sb.AppendLine($"  idx {at,3}: {count} target(s), {following} draw(s) follow");
            for (var t = 0; t < count; t++)
            {
                var info = multiBindTargets[(i * MaxTargetsPerBind) + t];
                sb.AppendLine($"      rtv{t} | {FormatName(info.Format),-28} | {info.Width,4}x{info.Height,-4} | 0x{info.Resource:X}");
            }
        }
    }

    private static string FormatName(DXGI_FORMAT format) => format switch
    {
        DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM => "R8G8B8A8_UNORM",
        DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB => "R8G8B8A8_UNORM_SRGB",
        DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_TYPELESS => "R8G8B8A8_TYPELESS",
        DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM => "B8G8R8A8_UNORM",
        DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB => "B8G8R8A8_UNORM_SRGB",
        DXGI_FORMAT.DXGI_FORMAT_R10G10B10A2_UNORM => "R10G10B10A2_UNORM",
        DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT => "R16G16B16A16_FLOAT",
        DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_UNORM => "R16G16B16A16_UNORM",
        DXGI_FORMAT.DXGI_FORMAT_R11G11B10_FLOAT => "R11G11B10_FLOAT",
        DXGI_FORMAT.DXGI_FORMAT_R16G16_FLOAT => "R16G16_FLOAT",
        DXGI_FORMAT.DXGI_FORMAT_R16G16_UNORM => "R16G16_UNORM",
        DXGI_FORMAT.DXGI_FORMAT_R8G8_UNORM => "R8G8_UNORM",
        DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT => "R32_FLOAT",
        DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT => "R16_FLOAT",
        DXGI_FORMAT.DXGI_FORMAT_R8_UNORM => "R8_UNORM",
        _ => $"format {(int)format}",
    };

    private void RecordMultiTarget(uint numViews, nint ppRtvs)
    {
        if (multiBindCount >= MaxMultiBinds || ppRtvs == 0)
            return;

        var slot = multiBindCount;
        var written = 0;
        var views = (ID3D11RenderTargetView**)ppRtvs;

        for (var i = 0; i < numViews && i < MaxTargetsPerBind; i++)
        {
            var view = views[i];
            if (view == null)
                continue;

            // A typeless texture is viewed as UNORM by one pass and SRGB by another. The view's format is the one written.
            D3D11_RENDER_TARGET_VIEW_DESC viewDesc;
            view->GetDesc(&viewDesc);

            ID3D11Resource* resource = null;
            view->GetResource(&resource);
            if (resource == null)
                continue;

            uint w = 0, h = 0;
            if (ComPtrUtil.TryQi<ID3D11Texture2D>((IUnknown*)resource, out var tex))
            {
                D3D11_TEXTURE2D_DESC desc;
                tex.Get()->GetDesc(&desc);
                w = desc.Width;
                h = desc.Height;
                tex.Dispose();
            }

            multiBindTargets[(slot * MaxTargetsPerBind) + written] = new TargetInfo((nint)resource, viewDesc.Format, w, h);
            written++;

            resource->Release();
        }

        if (written == 0)
            return;

        multiBindAt[slot] = bindCount;
        multiBindCounts[slot] = written;
        multiBindCount++;
    }

    private string? Flush()
    {
        lastFrameBindCount = bindCount;

        var sb = new StringBuilder();
        var bbList = new StringBuilder();
        for (var i = 0; i < knownBackbufferCount; i++)
            bbList.Append($"0x{knownBackbuffers[i]:X} ");
        sb.AppendLine($"Draw3D RT-bind sequence, one frame ({bindCount} binds, {drawCounter} draws; {knownBackbufferCount} backbuffers: {bbList}; present buffer 0x{presentBuffer:X})");

        sb.AppendLine($"  pre-UI callback: {InjectionDescription}");
        var bbIdx = new StringBuilder();
        for (var i = 0; i < bindCount; i++)
        {
            if (binds[i].IsBackbuffer)
                bbIdx.Append(i).Append(binds[i].HasDsv ? "(+dsv) " : " ");
        }

        sb.AppendLine($"  backbuffer binds at idx: {(bbIdx.Length == 0 ? "(none learned - re-run)" : bbIdx.ToString())}");
        sb.AppendLine("  'draws' = draw calls made into the PREVIOUS row's target (1 = a blit; a burst = a real pass, e.g. the UI).");
        sb.AppendLine("  A single-target two-channel float at half the display size is the shape of a velocity buffer.");
        sb.AppendLine("  idx | draws | #rtv | backbuffer | dsv |  size    | format                       | rtv0 resource");
        for (var i = 0; i < bindCount; i++)
        {
            var b = binds[i];
            var draws = i == 0 ? b.DrawCount : b.DrawCount - binds[i - 1].DrawCount;
            sb.AppendLine($"  {i,3} | {draws,5} |  {b.NumViews,2}  |    {(b.IsBackbuffer ? "YES" : " - ")}    | {(b.HasDsv ? "yes" : " - ")} | {b.Width,4}x{b.Height,-4} | {FormatName(b.Format),-28} | 0x{b.Rtv0Resource:X}");
        }

        AppendMultiTargets(sb);

        if (bindReport != null)
            return sb.ToString();

        NoireLogger.LogInfo(sb.ToString(), "[Draw3D] ");
        NoireLogger.PrintToChat($"Draw3D: captured {bindCount} binds / {drawCounter} draws this frame.");
        return null;
    }

    private void FinishBindReport(string? text = null)
    {
        Draw3DReportRequest? request;
        lock (bindArmGate)
        {
            request = bindReport;
            bindReport = null;
            state = 0;
        }

        request?.Finish(text);
    }

    public void Dispose()
    {
        FinishBindReport();
        InjectionEnabled = false;
        Injector = null;
        ShadowInjector = null;
        ShadowFrameBoundary = null;
        Capture = null;
        OpaqueDepthSnapshotter = null;
        WaterDepthSnapshotter = null;
        GBufferEndInjector = null;
        AoMerge = null;
        LightInjector = null;
        GBufferDrawObserver = null;
        GBufferSnapshotter = null;
        depthStencilWrites.Clear();
        opaqueDepthEnabled = false;
        census?.Dispose();
        census = null;
        shadowProbe?.Dispose();
        shadowProbe = null;
        onShadowProbeSummary = null;
        OnLightingPrewarm = null;

        omHook?.Dispose();
        drawIndexedHook?.Dispose();
        drawHook?.Dispose();
        drawIndexedInstancedHook?.Dispose();
        drawInstancedHook?.Dispose();
        rsSetViewportsHook?.Dispose();
        clearRtvHook?.Dispose();
        clearRtvHook = null;
        clearDsvHook?.Dispose();
        clearDsvHook = null;
        clearDsvDetour = null;
        copyResourceHook?.Dispose();
        copyResourceHook = null;
        copyResourceDetour = null;
        copyRegionHook?.Dispose();
        copyRegionHook = null;
        copyRegionDetour = null;
        clearRtvDetour = null;
        LightingCapture = null;
        omHook = null;
        drawIndexedHook = null;
        drawHook = null;
        drawIndexedInstancedHook = null;
        drawInstancedHook = null;
        rsSetViewportsHook = null;
        omDetour = null;
        drawIndexedDetour = null;
        drawDetour = null;
        drawIndexedInstancedDetour = null;
        drawInstancedDetour = null;
        rsSetViewportsDetour = null;
    }

    // These run thousands of times per frame on unnamed vtable slots.
    private static HookOptions DeviceHookOptions(string name) => new()
    {
        Name = name,
        AutoEnable = false,
        Guard = HookGuardMode.None,
        Verification = HookVerificationPolicy.Ignore,
        CollectStats = false,
    };

}
