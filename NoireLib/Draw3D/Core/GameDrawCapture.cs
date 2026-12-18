using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// Records, as the game draws them, the draws that light its G-buffer and the post effects its colour goes through,
// with everything bound, so Route A can replay them over a G-buffer of its own. Render thread only.
internal sealed unsafe partial class GameDrawCapture : IDisposable
{
    // A room with many lights draws one lighting pass per light, twice with the half-resolution tier. The store grows
    // up to MaxRecords; past it a frame cannot be replayed and says so.
    public const int InitialRecords = 256;
    public const int MaxRecords = 4096;
    public const int MaxConstantBuffers = 8;
    public const int MaxResources = 16;
    public const int MaxVertexBuffers = 2;
    public const int MaxTargets = 4;

    internal enum DrawKind : byte
    {
        Draw,
        DrawIndexed,
        DrawInstanced,
        DrawIndexedInstanced,
    }

    internal enum PostStage : byte
    {
        None,
        Fog,
        ToneMap,
        ToneAdjust,
    }

    internal struct DrawArgs
    {
        public DrawKind Kind;
        public uint Count;
        public uint Instances;
        public uint Start;
        public int BaseVertex;
        public uint StartInstance;
    }

    internal readonly record struct TargetInfo(nint Resource, DXGI_FORMAT ViewFormat, uint Width, uint Height);

    internal sealed class Record
    {
        public byte Package;
        public ushort Variant;
        public PostStage Post;
        public DrawArgs Args;

        public ID3D11VertexShader* Vs;
        public ID3D11PixelShader* Ps;
        public ID3D11InputLayout* Layout;
        public D3D_PRIMITIVE_TOPOLOGY Topology;
        public readonly nint[] Vbs = new nint[MaxVertexBuffers];
        public readonly uint[] VbStrides = new uint[MaxVertexBuffers];
        public readonly uint[] VbOffsets = new uint[MaxVertexBuffers];
        public ID3D11Buffer* Ib;
        public DXGI_FORMAT IbFormat;
        public uint IbOffset;

        // The game's buffers, for identity, and our copies of their contents at the draw.
        public readonly nint[] VsCbs = new nint[MaxConstantBuffers];
        public readonly nint[] PsCbs = new nint[MaxConstantBuffers];
        public readonly nint[] VsCbCopies = new nint[MaxConstantBuffers];
        public readonly nint[] PsCbCopies = new nint[MaxConstantBuffers];

        public readonly nint[] PsSrvs = new nint[MaxResources];

        // Our copy of a slot's texture as the draw read it, when the game wrote to it afterwards. Not owned.
        public readonly nint[] PsSrvsAsRead = new nint[MaxResources];
        public readonly nint[] PsSamplers = new nint[MaxResources];

        public ID3D11BlendState* Blend;
        public readonly float[] BlendFactor = new float[4];
        public uint SampleMask;
        public ID3D11DepthStencilState* DepthStencil;
        public uint StencilRef;
        public ID3D11RasterizerState* Rasterizer;
        public D3D11_VIEWPORT Viewport;

        public readonly TargetInfo[] Targets = new TargetInfo[MaxTargets];
        public int TargetCount;
        public TargetInfo DepthTarget;
        public bool ReadOnlyDepth;

        // The system buffers Route A patches, as the game last wrote them before the draw. Null when unknown.

        // A copy the game made between draws, in its place among them.
        public bool IsCopy;
        public nint CopySource;
        public nint CopyDestination;

        public void Release()
        {
            IsCopy = false;
            CopySource = 0;
            CopyDestination = 0;
            ComPtrUtil.Release(ref Vs);
            ComPtrUtil.Release(ref Ps);
            ComPtrUtil.Release(ref Layout);
            ComPtrUtil.Release(ref Ib);
            ComPtrUtil.Release(ref Blend);
            ComPtrUtil.Release(ref DepthStencil);
            ComPtrUtil.Release(ref Rasterizer);

            for (var i = 0; i < MaxVertexBuffers; i++)
                ReleaseUnknown(ref Vbs[i]);

            for (var i = 0; i < MaxResources; i++)
            {
                ReleaseUnknown(ref PsSrvs[i]);
                ReleaseUnknown(ref PsSamplers[i]);
            }

            Array.Clear(PsSrvsAsRead);
            Array.Clear(VsCbs);
            Array.Clear(PsCbs);
            Array.Clear(VsCbCopies);
            Array.Clear(PsCbCopies);
            TargetCount = 0;
            DepthTarget = default;
            Post = PostStage.None;
        }
    }

    // Our copies of the game's constant buffers, reused frame after frame by byte width.
    private sealed class CopyPool
    {
        public readonly List<nint> Buffers = new();
        public int Used;
    }

    private readonly GameShaderIdentity identity;
    private Record[] records = new Record[InitialRecords];
    private readonly Dictionary<uint, CopyPool> copyPools = new();
    private int recordCount;
    private int recordStamp = -1;

    private readonly TargetInfo[] gbufferTargets = new TargetInfo[8];
    private int gbufferTargetCount;
    private TargetInfo gbufferDepth;
    private int gbufferStamp = -1;

    private bool compositeSeen;
    private PostStage lastPost;

    // What the game cleared each target to this frame.
    private readonly Dictionary<nint, Vector4> clears = new();

    public GameDrawCapture(GameShaderIdentity identity)
    {
        Draw3DDiagnostics.ReplayMeter.ResetCapture();
        this.identity = identity;
        for (var i = 0; i < records.Length; i++)
            records[i] = new Record();
    }

    // The draws a frame met past MaxRecords. Such a frame lacks its composite and is not replayed.
    public int OverflowLastFrame { get; private set; }

    private int overflow;

    // Advanced at every frame boundary by the tap.
    private int frameStamp;

    public int FrameStamp
    {
        get => frameStamp;
        set
        {
            if (value != frameStamp && Draw3DDiagnostics.ReplayMeter.Enabled)
                Draw3DDiagnostics.ReplayMeter.CloseCapture(frameStamp, recordStamp == frameStamp ? recordCount : 0);
            frameStamp = value;
        }
    }

    public int Faults { get; private set; }

    public int RecordsLastFrame { get; private set; }

    // Last frame's draws after the composite, and the post effects among them by bit (1 << stage), captured or not.
    public int DrawsAfterCompositeLastFrame { get; private set; }

    public int PostsSeenLastFrame { get; private set; }

    // Last frame's pointlighting draws: those shading a lamp into the two light targets, and those rendering a lamp's
    // one-target shadow mask.
    public int PointLightDrawsLastFrame { get; private set; }

    public int ShadowMaskDrawsLastFrame { get; private set; }

    private int drawsAfterComposite;
    private int postsSeen;
    private int pointLightDraws;
    private int shadowMaskDraws;

    // The resources the frame's captured draws rendered into so far, and those of the point lights' mask draws.
    private readonly HashSet<nint> frameTargets = new();
    private readonly HashSet<nint> maskTargets = new();

    public bool HasGBuffer => HasGBufferFor(afterFrameBoundary: false);

    // At present time the frame boundary has passed and the frame just drawn is the previous stamp.
    public bool HasGBufferFor(bool afterFrameBoundary)
        => gbufferStamp == StampFor(afterFrameBoundary) && gbufferTargetCount >= 5 && gbufferDepth.Resource != 0;

    public ReadOnlySpan<TargetInfo> GBufferTargets => gbufferTargets.AsSpan(0, gbufferTargetCount);

    public TargetInfo GBufferDepth => gbufferDepth;

    // The records of the frame being drawn, in the order the game drew them.
    public ReadOnlySpan<Record> Records => RecordsFor(afterFrameBoundary: false);

    public ReadOnlySpan<Record> RecordsFor(bool afterFrameBoundary)
        => recordStamp == StampFor(afterFrameBoundary) ? records.AsSpan(0, recordCount) : ReadOnlySpan<Record>.Empty;

    public bool TryGetClear(nint resource, out Vector4 color) => clears.TryGetValue(resource, out color);

    public void OnClear(nint resource, float* color)
    {
        BeginFrameIfNeeded();
        clears[resource] = new Vector4(color[0], color[1], color[2], color[3]);
    }

    internal int StampFor(bool afterFrameBoundary) => afterFrameBoundary ? unchecked(FrameStamp - 1) : FrameStamp;

    internal void PublishCompletedReplayFrame() => Draw3DDiagnostics.ReplayMeter.PublishPresent(StampFor(afterFrameBoundary: true));

    // The frame stamp a replay reads at that point.
    public int StampOf(bool afterFrameBoundary) => StampFor(afterFrameBoundary);

    // The texture the lit composite last read as g_SamplerOcclusion. For identity only: not referenced.
    public nint OcclusionResource { get; private set; }

    // Copies count from the G-buffer bind to the last post effect, the stretch the replay covers.
    public void OnCopy(nint destination, nint source)
    {
        if (copyingOurs)
            return;

        BeginFrameIfNeeded();
        if (destination == 0 || source == 0 || gbufferStamp != FrameStamp || lastPost == PostStage.ToneAdjust)
            return;

        if (recordCount >= records.Length && !Grow())
        {
            overflow++;
            return;
        }

        var record = records[recordCount++];
        record.IsCopy = true;
        record.CopySource = source;
        record.CopyDestination = destination;
        record.Package = CopyPackage;
        record.Post = PostStage.None;
    }

    // Set while this capture copies the game's buffers or textures on the game's own context.
    private bool copyingOurs;

    // Marks a copy record: no shader package uses it.
    public const byte CopyPackage = 0xFE;

    // The frame's first geometry bind is the G-buffer the lighting reads. Empty slots past the last target are dropped.
    public void OnGBufferBind(uint numViews, nint ppRtvs, nint pDsv)
    {
        BeginFrameIfNeeded();
        if (gbufferStamp == FrameStamp)
            return;

        gbufferTargetCount = 0;
        var views = (ID3D11RenderTargetView**)ppRtvs;
        for (var i = 0; i < numViews && i < gbufferTargets.Length; i++)
        {
            gbufferTargets[i] = Describe(views[i]);
            if (gbufferTargets[i].Resource != 0)
                gbufferTargetCount = i + 1;
        }

        gbufferDepth = DescribeDepth((ID3D11DepthStencilView*)pDsv, out _);
        gbufferStamp = FrameStamp;
        OpenTimeline(numViews, ppRtvs, pDsv);
    }

    // A shadow mask draws into one target, a lamp's shading into two.
    private void CountPointLightDraw(ID3D11DeviceContext* ctx)
    {
        var targets = stackalloc ID3D11RenderTargetView*[2];
        ctx->OMGetRenderTargets(2, targets, null);
        var bound = 0;
        for (var i = 0; i < 2; i++)
        {
            if (targets[i] == null)
                continue;

            bound++;
            targets[i]->Release();
        }

        CountPointLightTargets(bound);
    }

    private void CountPointLightTargets(int bound)
    {
        if (bound == 1)
            shadowMaskDraws++;
        else if (bound == 2)
            pointLightDraws++;
    }

    public void OnDraw(ID3D11DeviceContext* ctx, in DrawArgs args)
    {
        IsLitCompositeDraw = false;
        var meter = Draw3DDiagnostics.ReplayMeter;
        var measure = meter.Enabled;
        long? started = measure && ReplayPerfMeter.IsSampled(FrameStamp) ? Stopwatch.GetTimestamp() : null;
        try
        {
            ID3D11PixelShader* ps = null;
            ctx->PSGetShader(&ps, null, null);
            if (ps == null)
                return;

            var post = PostStage.None;
            var known = identity.TryGet((nint)ps, out var entry);
            if (timelineOpen)
                LogDraw(ctx, ps, in args, known && entry.Package is GameShaderIdentity.DirectionalLighting or GameShaderIdentity.PointLighting
                    or GameShaderIdentity.SpotLighting or GameShaderIdentity.PlaneLighting or GameShaderIdentity.LineLighting or GameShaderIdentity.BgComposite);

            var countWithSnapshot = false;
            if (known)
            {
                if (entry.Package == GameShaderIdentity.BgComposite)
                    compositeSeen = true;
                else if (entry.Package == GameShaderIdentity.PointLighting)
                {
                    // Keep the count before frame rollover or record growth.
                    countWithSnapshot = recordStamp == FrameStamp && recordCount < records.Length;
                    if (!countWithSnapshot)
                        CountPointLightDraw(ctx);
                }
            }
            else
            {
                if (compositeSeen)
                    drawsAfterComposite++;

                // Each post effect once, in the game's order, after the composite.
                if (compositeSeen && identity.TryGetPost((nint)ps, out var stage))
                {
                    postsSeen |= 1 << (int)stage;
                    if (stage > lastPost)
                        post = stage;
                }

                if (post == PostStage.None)
                {
                    ps->Release();
                    return;
                }
            }

            BeginFrameIfNeeded();
            IsLitCompositeDraw = post == PostStage.None && entry.Package == GameShaderIdentity.BgComposite
                                 && entry.Variant == GameShaderIdentity.CompositeLitVariant && !litCompositeSeen;
            litCompositeSeen |= IsLitCompositeDraw;

            if (recordCount >= records.Length && !Grow())
            {
                overflow++;
                ps->Release();
                return;
            }

            var record = records[recordCount];
            record.Ps = ps;
            record.Package = post == PostStage.None ? entry.Package : (byte)0xFF;
            record.Variant = entry.Variant;
            record.Post = post;
            record.Args = args;

            if (!CaptureState(ctx, record, entry, post, countWithSnapshot))
            {
                record.Release();
                return;
            }

            recordCount++;
            if (post != PostStage.None)
                lastPost = post;
        }
        catch (Exception ex)
        {
            if (Faults++ == 0)
                NoireLogger.LogError(ex, "Draw3D: capturing a game lighting draw failed.", "[Draw3D] ");
        }
        finally
        {
            if (measure)
                meter.NoteCaptureDraw(FrameStamp, started is { } time ? Stopwatch.GetTimestamp() - time : null);
        }
    }

    private bool Grow()
    {
        if (records.Length >= MaxRecords)
            return false;

        var grown = new Record[Math.Min(records.Length * 2, MaxRecords)];
        Array.Copy(records, grown, records.Length);
        for (var i = records.Length; i < grown.Length; i++)
            grown[i] = new Record();

        records = grown;
        return true;
    }

    private void BeginFrameIfNeeded()
    {
        if (recordStamp == FrameStamp)
            return;

        RecordsLastFrame = recordStamp == FrameStamp - 1 ? recordCount : 0;
        DrawsAfterCompositeLastFrame = drawsAfterComposite;
        PostsSeenLastFrame = postsSeen;
        PointLightDrawsLastFrame = pointLightDraws;
        ShadowMaskDrawsLastFrame = shadowMaskDraws;
        OverflowLastFrame = overflow;
        drawsAfterComposite = 0;
        postsSeen = 0;
        pointLightDraws = 0;
        shadowMaskDraws = 0;
        overflow = 0;

        ReleaseRecords();
        recordStamp = FrameStamp;
        compositeSeen = false;
        litCompositeSeen = false;
        timelineOpen = false;
        clears.Clear();
        frameTargets.Clear();
        maskTargets.Clear();
        lastPost = PostStage.None;

        foreach (var pool in copyPools.Values)
            pool.Used = 0;

        BeginKeptFrame();
    }

    private bool CaptureState(ID3D11DeviceContext* ctx, Record record, in GameShaderIdentity.Entry entry, PostStage post, bool countWithSnapshot)
    {
        // Targets first: a lighting draw into anything but the main view's full-size targets is not ours to replay.
        var rtvs = stackalloc ID3D11RenderTargetView*[MaxTargets];
        ID3D11DepthStencilView* dsv = null;
        ctx->OMGetRenderTargets(MaxTargets, rtvs, &dsv);
        if (countWithSnapshot)
            CountPointLightTargets((rtvs[0] != null ? 1 : 0) + (rtvs[1] != null ? 1 : 0));
        record.TargetCount = 0;
        for (var i = 0; i < MaxTargets; i++)
        {
            if (rtvs[i] == null)
            {
                record.Targets[i] = default;
                continue;
            }

            record.Targets[i] = Describe(rtvs[i]);
            record.TargetCount = i + 1;
            rtvs[i]->Release();
        }

        for (var i = 0; i < record.TargetCount; i++)
        {
            if (record.Targets[i].Resource != 0)
                frameTargets.Add(record.Targets[i].Resource);
        }

        if (post == PostStage.None && entry.Package == GameShaderIdentity.PointLighting && record.TargetCount == 1 && record.Targets[0].Resource != 0)
            maskTargets.Add(record.Targets[0].Resource);

        record.DepthTarget = dsv != null ? DescribeDepth(dsv, out record.ReadOnlyDepth) : default;
        if (dsv != null)
            dsv->Release();

        if (post == PostStage.None && HasGBuffer)
        {
            var size = gbufferTargets[0];
            var target = record.Targets[0];
            var full = target.Width == size.Width && target.Height == size.Height;

            // The screen-space inputs of the lighting may be rendered at a fraction of the screen. The lighting and
            // the composite are not: a draw of theirs at another size belongs to another view or pass.
            var fraction = IsFraction(target.Width, size.Width, 2) && IsFraction(target.Height, size.Height, 2)
                           || IsFraction(target.Width, size.Width, 4) && IsFraction(target.Height, size.Height, 4);
            var inputPass = entry.Package is GameShaderIdentity.CreateViewPosition or GameShaderIdentity.DirectionalShadow or GameShaderIdentity.ShadowMask;
            if (record.TargetCount == 0 || !(full || (inputPass && fraction)))
                return false;
        }

        fixed (ID3D11VertexShader** p = &record.Vs)
            ctx->VSGetShader(p, null, null);
        fixed (ID3D11InputLayout** p = &record.Layout)
            ctx->IAGetInputLayout(p);
        fixed (D3D_PRIMITIVE_TOPOLOGY* p = &record.Topology)
            ctx->IAGetPrimitiveTopology(p);

        var vbs = stackalloc ID3D11Buffer*[MaxVertexBuffers];
        fixed (uint* strides = record.VbStrides)
        fixed (uint* offsets = record.VbOffsets)
            ctx->IAGetVertexBuffers(0, MaxVertexBuffers, vbs, strides, offsets);
        for (var i = 0; i < MaxVertexBuffers; i++)
            record.Vbs[i] = (nint)vbs[i];

        fixed (ID3D11Buffer** p = &record.Ib)
        fixed (DXGI_FORMAT* f = &record.IbFormat)
        fixed (uint* o = &record.IbOffset)
            ctx->IAGetIndexBuffer(p, f, o);

        var srvs = stackalloc ID3D11ShaderResourceView*[MaxResources];
        ctx->PSGetShaderResources(0, MaxResources, srvs);
        for (var i = 0; i < MaxResources; i++)
            record.PsSrvs[i] = (nint)srvs[i];

        var samplers = stackalloc ID3D11SamplerState*[MaxResources];
        ctx->PSGetSamplers(0, MaxResources, samplers);
        for (var i = 0; i < MaxResources; i++)
            record.PsSamplers[i] = (nint)samplers[i];

        fixed (ID3D11BlendState** p = &record.Blend)
        fixed (float* factor = record.BlendFactor)
        fixed (uint* mask = &record.SampleMask)
            ctx->OMGetBlendState(p, factor, mask);
        fixed (ID3D11DepthStencilState** p = &record.DepthStencil)
        fixed (uint* stencilRef = &record.StencilRef)
            ctx->OMGetDepthStencilState(p, stencilRef);
        fixed (ID3D11RasterizerState** p = &record.Rasterizer)
            ctx->RSGetState(p);

        var viewportCount = 1u;
        fixed (D3D11_VIEWPORT* vp = &record.Viewport)
            ctx->RSGetViewports(&viewportCount, vp);

        var psCbs = stackalloc ID3D11Buffer*[MaxConstantBuffers];
        var vsCbs = stackalloc ID3D11Buffer*[MaxConstantBuffers];
        ctx->PSGetConstantBuffers(0, MaxConstantBuffers, psCbs);
        ctx->VSGetConstantBuffers(0, MaxConstantBuffers, vsCbs);
        ID3D11Device* device = null;
        try
        {
            for (var i = 0; i < MaxConstantBuffers; i++)
            {
                record.PsCbs[i] = (nint)psCbs[i];
                record.VsCbs[i] = (nint)vsCbs[i];
            }

            // Every buffer is copied as it stands: the game rewrites its rings between draws. These copies are ours, not
            // the game's, and stay out of the copy records.
            copyingOurs = true;
            ctx->GetDevice(&device);
            for (var i = 0; i < MaxConstantBuffers; i++)
                record.PsCbCopies[i] = CopyOf(device, ctx, record, record.PsCbs[i], record.PsCbs, record.PsCbCopies, i);

            for (var i = 0; i < MaxConstantBuffers; i++)
            {
                var shared = IndexOf(record.PsCbs, record.VsCbs[i], MaxConstantBuffers);
                record.VsCbCopies[i] = shared >= 0
                    ? record.PsCbCopies[shared]
                    : CopyOf(device, ctx, record, record.VsCbs[i], record.VsCbs, record.VsCbCopies, i);
            }

            copyingOurs = false;
            if (post == PostStage.None)
                NoteReads(record);
            if (entry.Package == GameShaderIdentity.BgComposite && entry.Variant == GameShaderIdentity.CompositeLitVariant)
                OcclusionResource = ResourceOf((ID3D11ShaderResourceView*)record.PsSrvs[GameShaderIdentity.CompositeOcclusionSlot]);
            if (post == PostStage.None && entry.Package == GameShaderIdentity.PointLighting)
                LearnLightTemplate(device, ctx, record);
        }
        finally
        {
            copyingOurs = false;
            if (device != null)
                device->Release();

            for (var i = 0; i < MaxConstantBuffers; i++)
            {
                if (psCbs[i] != null)
                    psCbs[i]->Release();
                if (vsCbs[i] != null)
                    vsCbs[i]->Release();
            }
        }

        return true;
    }

    private static bool IsFraction(uint part, uint whole, uint divisor)
        => part > 0 && Math.Abs((long)part * divisor - whole) <= divisor;

    // The same game buffer bound twice in one stage is copied once. The patched system buffers are not copied.
    private nint CopyOf(ID3D11Device* device, ID3D11DeviceContext* ctx, Record record, nint buffer, nint[] stageBuffers, nint[] stageCopies, int slot)
    {
        if (buffer == 0 || device == null)
            return 0;

        var earlier = IndexOf(stageBuffers, buffer, slot);
        if (earlier >= 0)
            return stageCopies[earlier];

        D3D11_BUFFER_DESC desc;
        ((ID3D11Buffer*)buffer)->GetDesc(&desc);
        var copy = Rent(device, desc.ByteWidth);
        if (copy == 0)
            return 0;

        ctx->CopyResource((ID3D11Resource*)copy, (ID3D11Resource*)buffer);
        var meter = Draw3DDiagnostics.ReplayMeter;
        if (meter.Enabled)
            meter.NoteConstantCopy(FrameStamp, desc.ByteWidth);
        return copy;
    }

    private static int IndexOf(nint[] values, nint value, int count)
    {
        if (value == 0)
            return -1;

        for (var i = 0; i < count; i++)
        {
            if (values[i] == value)
                return i;
        }

        return -1;
    }

    private nint Rent(ID3D11Device* device, uint byteWidth)
    {
        if (!copyPools.TryGetValue(byteWidth, out var pool))
            copyPools[byteWidth] = pool = new CopyPool();

        if (pool.Used < pool.Buffers.Count)
            return pool.Buffers[pool.Used++];

        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = byteWidth,
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
        };

        ID3D11Buffer* created = null;
        if (device->CreateBuffer(&desc, null, &created) < 0 || created == null)
            return 0;

        pool.Buffers.Add((nint)created);
        pool.Used++;
        return (nint)created;
    }

    private static TargetInfo Describe(ID3D11RenderTargetView* rtv)
    {
        if (rtv == null)
            return default;

        D3D11_RENDER_TARGET_VIEW_DESC desc;
        rtv->GetDesc(&desc);
        ID3D11Resource* resource = null;
        rtv->GetResource(&resource);
        if (resource == null)
            return default;

        var size = SizeOf(resource);
        resource->Release();
        return new TargetInfo((nint)resource, desc.Format, size.Width, size.Height);
    }

    private static TargetInfo DescribeDepth(ID3D11DepthStencilView* dsv, out bool readOnly)
    {
        readOnly = false;
        if (dsv == null)
            return default;

        D3D11_DEPTH_STENCIL_VIEW_DESC desc;
        dsv->GetDesc(&desc);
        readOnly = desc.Flags != 0;
        ID3D11Resource* resource = null;
        dsv->GetResource(&resource);
        if (resource == null)
            return default;

        var size = SizeOf(resource);
        resource->Release();
        return new TargetInfo((nint)resource, desc.Format, size.Width, size.Height);
    }

    private static (uint Width, uint Height) SizeOf(ID3D11Resource* resource)
    {
        D3D11_RESOURCE_DIMENSION dimension;
        resource->GetType(&dimension);
        if (dimension != D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D)
            return (0, 0);

        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)resource)->GetDesc(&desc);
        return (desc.Width, desc.Height);
    }

    internal static nint ResourceOf(ID3D11ShaderResourceView* srv)
    {
        if (srv == null)
            return 0;

        ID3D11Resource* resource = null;
        srv->GetResource(&resource);
        if (resource == null)
            return 0;

        resource->Release();
        return (nint)resource;
    }

    private static void ReleaseUnknown(ref nint unknown)
    {
        if (unknown != 0)
            ((IUnknown*)unknown)->Release();
        unknown = 0;
    }

    private void ReleaseRecords()
    {
        for (var i = 0; i < recordCount; i++)
            records[i].Release();
        recordCount = 0;
    }

    internal void SuspendCapture()
    {
        if (recordStamp == FrameStamp)
            BeginKeptFrame();
        else
            BeginFrameIfNeeded();
        ReleaseRecords();
        recordStamp = -1;
        gbufferStamp = -1;
        gbufferTargetCount = 0;
        gbufferDepth = default;
        ReleaseTimeline();
    }

    public void Dispose()
    {
        Draw3DDiagnostics.ReplayMeter.ResetCapture();
        ReleaseRecords();
        recordStamp = -1;

        foreach (var pool in copyPools.Values)
        {
            foreach (var buffer in pool.Buffers)
            {
                if (buffer != 0)
                    ((IUnknown*)buffer)->Release();
            }
        }

        copyPools.Clear();
        ReleaseKept();
        ReleaseTimeline();
        ReleaseLightTemplate();
    }
}
