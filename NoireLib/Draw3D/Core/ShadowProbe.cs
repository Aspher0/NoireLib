using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// Synchronous GPU readback is bounded to one complete frame.
internal sealed unsafe class ShadowProbe : IDisposable
{
    private const int MaxGroups = 128;
    private const int MaxGroupCandidates = 512;
    private const int MaxReceiverDraws = 192;
    private const int MaxReceiverReads = 64;
    private const int MaxDirectReadbacks = 4;
    private const int MaxAtlasReadbacks = 2;
    private const int MaxAtlasLayouts = 8;
    private const int Requested = 1;
    private const int Capturing = 2;
    private const int MaxBufferBytes = 4096;
    private const int MaxStagingPool = 8;

    internal readonly record struct TextureRange(nint Texture, uint Mip, uint MipCount, uint Slice, uint SliceCount)
    {
        public bool Overlaps(in TextureRange other)
            => Texture != 0 && Texture == other.Texture
               && Overlaps(Mip, MipCount, other.Mip, other.MipCount)
               && Overlaps(Slice, SliceCount, other.Slice, other.SliceCount);

        private static bool Overlaps(uint first, uint count, uint other, uint otherCount)
            => count > 0 && otherCount > 0 && first < (ulong)other + otherCount && other < (ulong)first + count;
    }

    private readonly record struct DepthView(TextureRange Range, DXGI_FORMAT Format, uint Width, uint Height, bool ReadOnly);
    private readonly record struct ReceiverRead(byte Package, ushort Variant, int Slot, TextureRange Range);

    internal enum MatrixReadback : byte
    {
        None,
        Direct,
        Atlas,
    }

    private readonly StringBuilder report = new();
    private readonly object armGate = new();
    private Draw3DReportRequest? requestedReport;
    private readonly Dictionary<DepthView, int> depthViews = new();
    private readonly Dictionary<nint, int> retainedTextures = new();
    private readonly HashSet<ReceiverRead> receiverReads = new();
    private int state;
    private int targetBinds;
    private int bindsSeen;
    private int groupsSeen;
    private int groupsInspected;
    private int groupDraws;
    private int directReadbacks;
    private int atlasReadbacks;
    private int atlasLayouts;
    private int changedTargets;
    private nint shadowTarget;
    private DepthView targetAtBind;
    private bool omittedTargets;
    private bool failed;

    private readonly ID3D11Buffer*[] stagingPool = new ID3D11Buffer*[MaxStagingPool];
    private readonly int[] stagingSizes = new int[MaxStagingPool];
    private int stagingCount;

    public bool Armed => Volatile.Read(ref state) == Capturing;

    public bool HasGroup => Armed && !failed && groupDraws > 0;

    public void OnFault(Exception ex)
    {
        failed = true;
        NoireLogger.LogError(ex, "Draw3D: shadow probe stopped before the end of the frame.", "[Draw3D] ");
    }

    public bool Arm(Draw3DReportRequest? request = null)
    {
        lock (armGate)
        {
            if (state != 0 || request?.Cancellation.IsCancellationRequested == true)
                return false;

            requestedReport = request;
            Volatile.Write(ref state, Requested);
            return true;
        }
    }

    public bool Cancel()
    {
        return Finish(null);
    }

    public void OnTargetsBound(nint dsv, bool isMainSceneDepth)
    {
        targetBinds++;
        shadowTarget = isMainSceneDepth ? 0 : dsv;
        targetAtBind = default;
        groupDraws = 0;
        if (dsv != 0)
            bindsSeen++;
    }

    public void OnDepthTarget(ID3D11DepthStencilView* view)
    {
        if (!failed)
            targetAtBind = CaptureTarget(view, drawn: false);
    }

    private DepthView CaptureTarget(ID3D11DepthStencilView* view, bool drawn)
    {
        D3D11_DEPTH_STENCIL_VIEW_DESC viewDesc;
        view->GetDesc(&viewDesc);
        var readOnly = (viewDesc.Flags & (uint)D3D11_DSV_FLAG.D3D11_DSV_READ_ONLY_DEPTH) != 0;

        ID3D11Resource* resource = null;
        view->GetResource(&resource);
        if (resource == null)
            return default;

        var keepResource = false;
        try
        {
            uint width = 0, height = 0;
            D3D11_RESOURCE_DIMENSION dimension;
            resource->GetType(&dimension);
            if (dimension == D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D)
            {
                D3D11_TEXTURE2D_DESC desc;
                ((ID3D11Texture2D*)resource)->GetDesc(&desc);
                width = desc.Width;
                height = desc.Height;
            }

            var texture = (nint)resource;
            var range = viewDesc.ViewDimension switch
            {
                D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D => new TextureRange(texture, viewDesc.Texture2D.MipSlice, 1, 0, 1),
                D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2DARRAY => new TextureRange(texture, viewDesc.Texture2DArray.MipSlice, 1, viewDesc.Texture2DArray.FirstArraySlice, viewDesc.Texture2DArray.ArraySize),
                D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2DMS => new TextureRange(texture, 0, 1, 0, 1),
                D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2DMSARRAY => new TextureRange(texture, 0, 1, viewDesc.Texture2DMSArray.FirstArraySlice, viewDesc.Texture2DMSArray.ArraySize),
                _ => new TextureRange(texture, 0, 0, 0, 0),
            };
            var target = new DepthView(range, viewDesc.Format, width, height, readOnly);
            if (depthViews.TryGetValue(target, out var groups))
            {
                if (drawn)
                    depthViews[target] = groups + 1;
            }
            else if (depthViews.Count < MaxGroups)
            {
                depthViews.Add(target, drawn ? 1 : 0);
                // Keep identity until the receiver records are read, even if the game replaces the map.
                keepResource = retainedTextures.TryAdd(texture, retainedTextures.Count + 1);
            }
            else
            {
                omittedTargets = true;
            }

            return target;
        }
        finally
        {
            if (!keepResource)
                resource->Release();
        }
    }

    public void OnGameDraw()
    {
        if (shadowTarget != 0 && !failed)
            groupDraws++;
    }

    public void OnGroupEnd(ID3D11DeviceContext* ctx, string boundary, bool injectionEligible)
    {
        var draws = groupDraws;
        groupDraws = 0;
        groupsSeen++;
        if (groupsSeen > MaxGroups
            && (groupsSeen > MaxGroupCandidates || groupsInspected >= MaxGroups + MaxDirectReadbacks + MaxAtlasReadbacks || !WantsLateReadback(ctx)))
            return;

        groupsInspected++;
        // A command list or alternate OM bind can change the target behind the tap.
        ID3D11DepthStencilView* current = null;
        ctx->OMGetRenderTargets(0, null, &current);
        DepthView target;
        try
        {
            if (current == null || (nint)current != shadowTarget)
            {
                changedTargets++;
                report.AppendLine($"    group {groupsSeen}, {boundary}: depth target changed outside the tapped bind");
                return;
            }

            target = CaptureTarget(current, drawn: true);
        }
        finally
        {
            if (current != null)
                current->Release();
        }

        var writesDepth = !target.ReadOnly && DepthWritesEnabled(ctx);

        // Group-end state is the state the shadow injector actually uses.
        uint viewportCount = D3D11.D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE;
        var viewports = stackalloc D3D11_VIEWPORT[(int)D3D11.D3D11_VIEWPORT_AND_SCISSORRECT_OBJECT_COUNT_PER_PIPELINE];
        ctx->RSGetViewports(&viewportCount, viewports);
        var viewport = viewportCount > 0 ? viewports[0] : default;

        ID3D11VertexShader* shader = null;
        ctx->VSGetShader(&shader, null, null);
        var shaderAddress = (nint)shader;
        ShadowCameraLayout? layout = null;
        try
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"    group {groupsSeen}, {boundary}, {TargetLabel(target.Range.Texture)} mip {target.Range.Mip} slice {target.Range.Slice}+{target.Range.SliceCount}, {draws} game draws, viewport {viewport.TopLeftX:G6},{viewport.TopLeftY:G6} {viewport.Width:G6}x{viewport.Height:G6} ({viewportCount}), VS 0x{shaderAddress:X}, depth writes {writesDepth}, injector eligible {injectionEligible}");
            if (writesDepth && IsTallAtlas(target.Width, target.Height) && atlasLayouts < MaxAtlasLayouts)
            {
                atlasLayouts++;
                var bytecode = GameRenderSources.FindVertexShaderBytecode(shaderAddress);
                layout = ShadowCameraLayout.Read(bytecode, out var hasBinding);
                report.AppendLine(layout is { } camera
                    ? $"      reflected camera: b{camera.Slot}, view @{camera.ViewOffset}, projection @{camera.ClipOffset}"
                    : bytecode.IsEmpty ? "      camera layout unobserved (VS bytecode not in renderer packages)"
                    : hasBinding ? "      camera layout unsupported" : "      camera binding not resolved");
            }
        }
        finally
        {
            if (shader != null)
                shader->Release();
        }

        var sampleSlot = layout?.Slot ?? 0;
        var bound = stackalloc ID3D11Buffer*[3];
        ctx->VSGetConstantBuffers(0, 2, bound);
        bound[2] = null;
        if (sampleSlot > 1)
            ctx->VSGetConstantBuffers(sampleSlot, 1, &bound[2]);
        try
        {
            for (var i = 0; i < (sampleSlot > 1 ? 3 : 2); i++)
            {
                var slot = i < 2 ? (uint)i : sampleSlot;
                var buffer = bound[i];
                if (buffer == null)
                {
                    report.AppendLine($"      b{slot}: unbound");
                    continue;
                }

                D3D11_BUFFER_DESC desc;
                buffer->GetDesc(&desc);
                report.AppendLine($"      b{slot}: 0x{(nint)buffer:X} {desc.ByteWidth} B");
                if (slot != sampleSlot || !writesDepth)
                    continue;
                if (layout is { } reflected && !reflected.Fits(desc.ByteWidth))
                {
                    report.AppendLine("        bound buffer does not cover the reflected windows");
                    continue;
                }

                var readback = SelectReadback(desc.ByteWidth, target.Width, target.Height, directReadbacks, atlasReadbacks);
                if (readback == MatrixReadback.None)
                    continue;

                if (readback == MatrixReadback.Direct)
                    directReadbacks++;
                else
                    atlasReadbacks++;

                var rectCount = 1u;
                RECT rect;
                ctx->RSGetScissorRects(&rectCount, &rect);
                if (rectCount > 0)
                    report.AppendLine($"        first scissor rect: {rect.left},{rect.top} to {rect.right},{rect.bottom}");
                ScanConstants(ctx, buffer, (int)desc.ByteWidth, layout);
            }
        }
        finally
        {
            if (bound[0] != null)
                bound[0]->Release();
            if (bound[1] != null)
                bound[1]->Release();
            if (bound[2] != null)
                bound[2]->Release();
        }
    }

    private bool WantsLateReadback(ID3D11DeviceContext* ctx)
    {
        if (IsTallAtlas(targetAtBind.Width, targetAtBind.Height) && atlasLayouts < MaxAtlasLayouts)
            return true;
        if (directReadbacks >= MaxDirectReadbacks && atlasReadbacks >= MaxAtlasReadbacks)
            return false;

        ID3D11Buffer* b0 = null;
        ctx->VSGetConstantBuffers(0, 1, &b0);
        if (b0 == null)
            return false;

        D3D11_BUFFER_DESC desc;
        b0->GetDesc(&desc);
        b0->Release();
        return SelectReadback(desc.ByteWidth, targetAtBind.Width, targetAtBind.Height, directReadbacks, atlasReadbacks) != MatrixReadback.None;
    }

    internal static MatrixReadback SelectReadback(uint byteWidth, uint targetWidth, uint targetHeight, int directTaken, int atlasTaken)
    {
        if (byteWidth == ShadowInject.DirectVpSize)
            return directTaken < MaxDirectReadbacks ? MatrixReadback.Direct : MatrixReadback.None;

        // A tall atlas is a useful diagnostic candidate, not enough to identify its receiver.
        return IsTallAtlas(targetWidth, targetHeight) && byteWidth is >= ShadowInject.ClipOffset + ShadowInject.ClipSize and <= MaxBufferBytes
            && atlasTaken < MaxAtlasReadbacks
            ? MatrixReadback.Atlas : MatrixReadback.None;
    }

    private static bool IsTallAtlas(uint width, uint height) => width > 0 && height >= (ulong)width * 4;

    private static bool DepthWritesEnabled(ID3D11DeviceContext* ctx)
    {
        ID3D11DepthStencilState* depthState = null;
        ctx->OMGetDepthStencilState(&depthState, null);
        if (depthState == null)
            return true;

        D3D11_DEPTH_STENCIL_DESC desc;
        depthState->GetDesc(&desc);
        depthState->Release();
        return desc.DepthEnable != 0 && desc.DepthWriteMask == D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL;
    }

    public bool OnFrameBoundary(string? summary = null, ReadOnlySpan<GameDrawCapture.Record> receiverRecords = default)
    {
        if (Volatile.Read(ref requestedReport)?.Cancellation.IsCancellationRequested == true)
            return Cancel();

        if (Armed)
        {
            string? text = null;
            try
            {
                AppendTargets();
                AppendReceivers(receiverRecords);
                report.AppendLine($"  {targetBinds} OM binds, {bindsSeen} depth-only binds, {groupsSeen} non-main groups with draws, {groupsInspected} inspected, {changedTargets} changed targets, {groupDraws} draws in the unclosed group; {directReadbacks} direct and {atlasReadbacks} atlas readback attempts");
                var capture = failed ? "partial capture" : "complete frame";
                text = $"Draw3D shadow probe, {capture}: {summary ?? "no queue statistics"}\n{report}";
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "Draw3D: could not complete the shadow probe report.", "[Draw3D] ");
            }
            return Finish(text, !failed);
        }

        if (Interlocked.CompareExchange(ref state, Capturing, Requested) != Requested)
            return false;

        failed = false;
        targetBinds = 0;
        bindsSeen = 0;
        groupsSeen = 0;
        groupsInspected = 0;
        groupDraws = 0;
        changedTargets = 0;
        directReadbacks = 0;
        atlasReadbacks = 0;
        atlasLayouts = 0;
        shadowTarget = 0;
        targetAtBind = default;
        omittedTargets = false;
        return true;
    }

    private void ClearReport()
    {
        foreach (var (texture, _) in retainedTextures)
            ((ID3D11Resource*)texture)->Release();
        retainedTextures.Clear();
        depthViews.Clear();
        receiverReads.Clear();
        report.Clear();
    }

    private string TargetLabel(nint texture) => retainedTextures.TryGetValue(texture, out var ordinal)
        ? "target #" + ordinal.ToString(CultureInfo.InvariantCulture)
        : "target unknown";

    private void AppendTargets()
    {
        foreach (var (target, groups) in depthViews)
        {
            var range = target.Range;
            report.AppendLine($"  bound depth {TargetLabel(range.Texture)}: {target.Format}, {target.Width}x{target.Height}, mip {range.Mip}+{range.MipCount}, slice {range.Slice}+{range.SliceCount}, read-only {target.ReadOnly}, {groups} inspected groups with game draws");
        }

        if (omittedTargets)
            report.AppendLine("  depth target list truncated");
    }

    internal static bool IsShadowReceiver(GameDrawCapture.Record record)
        => !record.IsCopy && record.Post == GameDrawCapture.PostStage.None
           && (record.Package is GameShaderIdentity.DirectionalShadow or GameShaderIdentity.ShadowMask
               || (record.Package == GameShaderIdentity.PointLighting && record.TargetCount == 1));

    private void AppendReceivers(ReadOnlySpan<GameDrawCapture.Record> records)
    {
        if (records.IsEmpty)
        {
            report.AppendLine("  shadow receiver inputs unobserved (no game-light replay records for this frame)");
            return;
        }

        report.AppendLine("  captured native receiver inputs (original SRVs from size-filtered replay records; unmatched depth writes or consumers may be unobserved):");
        var seen = 0;
        var omitted = false;
        foreach (var record in records)
        {
            if (!IsShadowReceiver(record))
                continue;

            if (seen >= MaxReceiverDraws || receiverReads.Count >= MaxReceiverReads)
            {
                omitted = true;
                break;
            }

            seen++;
            for (var slot = 0; slot < GameDrawCapture.MaxResources; slot++)
            {
                var view = (ID3D11ShaderResourceView*)record.PsSrvs[slot];
                var texture = GameDrawCapture.ResourceOf(view);
                if (texture == 0)
                    continue;

                D3D11_SHADER_RESOURCE_VIEW_DESC desc;
                view->GetDesc(&desc);
                var range = ReadRange(texture, in desc);
                var sameTexture = false;
                var matchingViews = 0;
                var groups = 0;
                foreach (var (target, count) in depthViews)
                {
                    if (target.Range.Texture != texture)
                        continue;

                    sameTexture = true;
                    if (target.Range.Overlaps(in range))
                    {
                        matchingViews++;
                        groups += count;
                    }
                }

                if (!sameTexture && !CanSampleDepth(desc.Format))
                    continue;

                var key = new ReceiverRead(record.Package, record.Variant, slot, range);
                if (receiverReads.Contains(key))
                    continue;
                if (receiverReads.Count >= MaxReceiverReads)
                {
                    omitted = true;
                    break;
                }

                receiverReads.Add(key);
                var match = matchingViews > 0 ? $"overlaps {matchingViews} bound depth views ({groups} observed groups with draws)"
                    : sameTexture ? "same texture; overlapping subresource unobserved" : "producer unobserved";
                report.AppendLine($"    pass {record.Package}/{record.Variant} t{slot}: {TargetLabel(texture)} {desc.Format} mip {range.Mip}+{range.MipCount} slice {range.Slice}+{range.SliceCount}; {match}");
            }
        }

        report.AppendLine($"    {seen} captured receiver draws inspected, {receiverReads.Count} distinct relevant inputs{(omitted ? " (list truncated)" : string.Empty)}");
    }

    private static bool CanSampleDepth(DXGI_FORMAT format)
        => format is DXGI_FORMAT.DXGI_FORMAT_R16_UNORM or DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT
            or DXGI_FORMAT.DXGI_FORMAT_R24_UNORM_X8_TYPELESS or DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT_X8X24_TYPELESS;

    private static TextureRange ReadRange(nint texture, in D3D11_SHADER_RESOURCE_VIEW_DESC desc) => desc.ViewDimension switch
    {
        D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D => new(texture, desc.Texture2D.MostDetailedMip, desc.Texture2D.MipLevels, 0, 1),
        D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2DARRAY => new(texture, desc.Texture2DArray.MostDetailedMip, desc.Texture2DArray.MipLevels, desc.Texture2DArray.FirstArraySlice, desc.Texture2DArray.ArraySize),
        D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURECUBE => new(texture, desc.TextureCube.MostDetailedMip, desc.TextureCube.MipLevels, 0, 6),
        D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURECUBEARRAY => new(texture, desc.TextureCubeArray.MostDetailedMip, desc.TextureCubeArray.MipLevels, desc.TextureCubeArray.First2DArrayFace, desc.TextureCubeArray.NumCubes * 6),
        D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2DMS => new(texture, 0, 1, 0, 1),
        D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2DMSARRAY => new(texture, 0, 1, desc.Texture2DMSArray.FirstArraySlice, desc.Texture2DMSArray.ArraySize),
        _ => new(texture, 0, 0, 0, 0),
    };

    private bool Finish(string? text, bool successful = true)
    {
        Draw3DReportRequest? request;
        lock (armGate)
        {
            if (state == 0)
                return false;

            request = requestedReport;
            requestedReport = null;
            ClearReport();
            Volatile.Write(ref state, 0);
        }

        if (request != null)
            request.Finish(successful ? text : null);
        else if (text != null)
            NoireLogger.LogInfo(text, "[Draw3D] ");

        return true;
    }

    private void ScanConstants(ID3D11DeviceContext* ctx, ID3D11Buffer* buffer, int byteWidth, ShadowCameraLayout? layout)
    {
        var staging = AcquireStaging(ctx, byteWidth);
        if (staging == null)
        {
            report.AppendLine("        no staging buffer");
            return;
        }

        ctx->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)buffer);

        D3D11_MAPPED_SUBRESOURCE mapped;
        if (ctx->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped) < 0 || mapped.pData == null)
        {
            report.AppendLine("        map failed");
            return;
        }

        try
        {
            var floats = new ReadOnlySpan<float>(mapped.pData, byteWidth / sizeof(float));
            if (byteWidth == ShadowInject.DirectVpSize)
            {
                var matrix = MemoryMarshal.Read<Matrix4x4>(MemoryMarshal.AsBytes(floats));
                report.AppendLine(CultureInfo.InvariantCulture, $"        direct VP determinant: {matrix.GetDeterminant():G9}");
                DescribeRows(floats, 0);
            }
            else if (layout is { } camera)
            {
                DescribeRows(floats.Slice(camera.ViewOffset / sizeof(float), ShadowInject.ViewSize / sizeof(float)), camera.ViewOffset);
                DescribeRows(floats.Slice(camera.ClipOffset / sizeof(float), ShadowInject.ClipSize / sizeof(float)), camera.ClipOffset);
            }
            else if (byteWidth >= ShadowInject.ClipOffset + ShadowInject.ClipSize)
            {
                report.AppendLine("        raw b0 windows (layout unverified)");
                DescribeRows(floats[..(ShadowInject.ViewSize / sizeof(float))], 0);
                DescribeRows(floats.Slice(ShadowInject.ClipOffset / sizeof(float), ShadowInject.ClipSize / sizeof(float)), ShadowInject.ClipOffset);
            }
            else
            {
                report.AppendLine("        unsupported layout");
            }
        }
        finally
        {
            ctx->Unmap((ID3D11Resource*)staging, 0);
        }
    }

    private void DescribeRows(ReadOnlySpan<float> values, int byteOffset)
    {
        for (var i = 0; i < values.Length; i += 4)
            report.AppendLine(CultureInfo.InvariantCulture, $"        @{byteOffset + (i * sizeof(float)),3}: {values[i]:G9} {values[i + 1]:G9} {values[i + 2]:G9} {values[i + 3]:G9}");
    }

    private ID3D11Buffer* AcquireStaging(ID3D11DeviceContext* ctx, int byteWidth)
    {
        for (var i = 0; i < stagingCount; i++)
        {
            if (stagingSizes[i] == byteWidth)
                return stagingPool[i];
        }

        if (stagingCount >= MaxStagingPool)
            return null;

        ID3D11Device* device = null;
        ctx->GetDevice(&device);
        if (device == null)
            return null;

        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)byteWidth,
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };

        ID3D11Buffer* buffer = null;
        var created = device->CreateBuffer(&desc, null, &buffer) >= 0 && buffer != null;
        device->Release();
        if (!created)
            return null;

        stagingPool[stagingCount] = buffer;
        stagingSizes[stagingCount] = byteWidth;
        stagingCount++;
        return buffer;
    }

    public void Dispose()
    {
        for (var i = 0; i < stagingCount; i++)
        {
            if (stagingPool[i] != null)
            {
                stagingPool[i]->Release();
                stagingPool[i] = null;
            }
        }

        stagingCount = 0;
        Cancel();
    }
}
