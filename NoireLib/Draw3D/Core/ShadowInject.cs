using NoireLib.Draw3D.Geometry;
using System;
using System.Collections.Generic;
using System.Numerics;
using TerraFX.Interop.DirectX;

namespace NoireLib.Draw3D.Core;

// Draws at the end of each shadow draw group, with the last caster's constants still bound. A bind's first draw does not reliably carry the owning pass.
// The game re-renders a cached light map only when it sees a change near that light.
internal sealed unsafe class ShadowInject : IDisposable
{
    internal readonly record struct Item(Mesh Mesh, Matrix4x4 World);

    // The probe also reports the known native projection offset.
    internal const int ViewSize = 48;
    internal const int ClipOffset = 288;
    internal const int ClipSize = 64;

    // Legacy direct world-to-clip layout.
    internal const int DirectVpSize = 64;

    private const int MatrixBufferSize = ViewSize + ClipSize;

    private const int MaxScratchPool = 8;
    private const int MaxCameraLayouts = 128;
    private const int ShaderLookupRetryMs = 1000;

    private readonly record struct CameraEntry(ShadowCameraLayout? Layout, bool HasCameraBinding, long RetryAt);


    // The shadow passes run before the frame's submissions arrive. They draw the previous frame's set.
    private readonly object gate = new();
    private bool disposed;
    private List<Item> pending = new(16);
    private List<Item> active = new(16);

    private readonly StateGuard guard = new();
    private readonly ShadowObjectConstants objectConstants = new();

    private readonly Dictionary<nint, CameraEntry> cameraLayouts = new(MaxCameraLayouts);
    private readonly nint[] cameraOrder = new nint[MaxCameraLayouts];
    private int nextCamera;

    private GpuBuffer? objectCb;
    private ID3D11Buffer* matrixBuffer;
    private ID3D11ShaderResourceView* matrixSrv;

    private readonly bool[] tracedModes = new bool[2];
    private ID3D11Buffer* traceStaging;
    private readonly ID3D11Buffer*[] scratchPool = new ID3D11Buffer*[MaxScratchPool];
    private readonly int[] scratchSizes = new int[MaxScratchPool];
    private int scratchCount;

    // Cloning keeps the map's depth bias. The game's front-face convention can cull every triangle.
    private readonly ID3D11RasterizerState*[] cullSources = new ID3D11RasterizerState*[MaxScratchPool];
    private readonly ID3D11RasterizerState*[] cullVariants = new ID3D11RasterizerState*[MaxScratchPool];
    private int cullCount;

    public int LastInjectedCount { get; private set; }

    internal int LastDrawCalls { get; private set; }

    // The near-field map is redrawn every frame.
    public int LastNearFieldCount { get; private set; }

    public int LastBindCount { get; private set; }

    public int LastEnteredCount { get; private set; }

    public int LastSkippedCount { get; private set; }

    private int bindsThisFrame;
    private int drawCallsThisFrame;
    private int enteredThisFrame;
    private int skippedThisFrame;
    private int nearFieldThisFrame;
    private int otherSlotThisFrame;
    private int cameraMissingThisFrame;
    private int noDepthThisFrame;

    internal string DescribeActiveFrame()
    {
        lock (gate)
            return $"{active.Count} active casters, {pending.Count} queued for next frame, groups entered {enteredThisFrame}, drawn {bindsThisFrame}, draw calls {drawCallsThisFrame}, object CB uploads/binds {objectConstants.Uploads}/{objectConstants.Binds}, skipped {skippedThisFrame}, reflected non-b0 {otherSlotThisFrame}, direct-VP {nearFieldThisFrame}, camera unavailable {cameraMissingThisFrame}, no depth writes {noDepthThisFrame}, meshes in last completed group {(bindsThisFrame > 0 ? LastInjectedCount : 0)}";
    }

    public bool HasWork
    {
        get
        {
            lock (gate)
                return !disposed && (active.Count > 0 || pending.Count > 0);
        }
    }

    public void Enqueue(in Item item)
    {
        lock (gate)
        {
            if (!disposed)
                pending.Add(item);
        }
    }

    public void Clear()
    {
        lock (gate)
            ClearQueues();
    }

    private void ClearQueues()
    {
        pending.Clear();
        active.Clear();
        tracedModes[0] = false;
        tracedModes[1] = false;
    }

    public void OnFrameBoundary()
    {
        lock (gate)
        {
            if (disposed)
                return;

            (active, pending) = (pending, active);
            pending.Clear();
            objectConstants.BeginFrame();
        }

        LastBindCount = bindsThisFrame;
        LastDrawCalls = drawCallsThisFrame;
        LastEnteredCount = enteredThisFrame;
        LastSkippedCount = skippedThisFrame;
        LastNearFieldCount = nearFieldThisFrame;
        bindsThisFrame = 0;
        drawCallsThisFrame = 0;
        enteredThisFrame = 0;
        skippedThisFrame = 0;
        nearFieldThisFrame = 0;
        otherSlotThisFrame = 0;
        cameraMissingThisFrame = 0;
        noDepthThisFrame = 0;
    }

    public void Execute(RenderDevice device, ShaderLibrary shaders, ID3D11DeviceContext* ctx)
    {
        lock (gate)
        {
            if (disposed || active.Count == 0)
                return;
        }

        enteredThisFrame++;

        if (!ShadowCameraLayout.WritesDepth(ctx))
        {
            skippedThisFrame++;
            noDepthThisFrame++;
            return;
        }

        if (!TryGetCamera(ctx, out var camera) || (camera.HasCameraBinding && camera.Layout == null))
        {
            skippedThisFrame++;
            cameraMissingThisFrame++;
            return;
        }

        var slot = camera.Layout?.Slot ?? 0;
        ID3D11Buffer* gameCb = null;
        ctx->VSGetConstantBuffers(slot, 1, &gameCb);
        if (gameCb == null)
        {
            skippedThisFrame++;
            cameraMissingThisFrame++;
            return;
        }

        ShaderPipeline pipeline;
        var mode = 0f;
        try
        {
            D3D11_BUFFER_DESC desc;
            gameCb->GetDesc(&desc);
            if (!(camera.Layout?.Fits(desc.ByteWidth) ?? ShadowCameraLayout.IsLegacyDirect(desc.ByteWidth)))
            {
                skippedThisFrame++;
                cameraMissingThisFrame++;
                return;
            }

            var shadowPipeline = shaders.GetShadowDepth(device);
            if (shadowPipeline == null || !EnsureMatrixResources(device))
            {
                skippedThisFrame++;
                return;
            }

            pipeline = shadowPipeline;
            // A constant buffer cannot be the source of a partial copy on every runtime.
            var scratch = AcquireScratch(device, (int)desc.ByteWidth);
            if (scratch == null)
            {
                skippedThisFrame++;
                return;
            }

            ctx->CopyResource((ID3D11Resource*)scratch, (ID3D11Resource*)gameCb);
            if (camera.Layout is { } layout)
            {
                CopyWindow(ctx, scratch, layout.ViewOffset, 0, ViewSize);
                CopyWindow(ctx, scratch, layout.ClipOffset, ViewSize, ClipSize);
            }
            else
            {
                mode = 1f;
                CopyWindow(ctx, scratch, 0, ViewSize, DirectVpSize);
            }
        }
        finally
        {
            gameCb->Release();
        }

        var modeIndex = mode < 0.5f ? 0 : 1;
        if (!tracedModes[modeIndex])
        {
            tracedModes[modeIndex] = true;
            TraceOnce(device, ctx, mode);
        }

        guard.Capture(ctx);
        try
        {
            ctx->IASetInputLayout(pipeline.Layout);
            ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->VSSetShader(pipeline.Vs, null, 0);
            ctx->PSSetShader(null, null, 0); // the bound target set has no color views

            ID3D11RasterizerState* gameRaster = null;
            ctx->RSGetState(&gameRaster);
            var noCull = CullNoneVariant(device, gameRaster);
            if (gameRaster != null)
                gameRaster->Release();
            if (noCull != null)
                ctx->RSSetState(noCull);

            var srv = matrixSrv;
            ctx->VSSetShaderResources(0, 1, &srv);

            var drawn = DrawActive(device, ctx, mode);

            LastInjectedCount = drawn;
            if (drawn > 0)
            {
                bindsThisFrame++;
                if (mode >= 0.5f)
                    nearFieldThisFrame++;
                else if (slot != 0)
                    otherSlotThisFrame++;
            }
        }
        finally
        {
            guard.Restore(ctx);
        }
    }

    private bool TryGetCamera(ID3D11DeviceContext* ctx, out CameraEntry camera)
    {
        camera = default;
        ID3D11VertexShader* shader = null;
        ctx->VSGetShader(&shader, null, null);
        if (shader == null)
            return false;

        try
        {
            var key = (nint)shader;
            var cached = cameraLayouts.TryGetValue(key, out camera);
            if (cached && (camera.RetryAt == 0 || Environment.TickCount64 < camera.RetryAt))
                return true;

            var bytecode = GameRenderSources.FindVertexShaderBytecode(key);
            var layout = ShadowCameraLayout.Read(bytecode, out var hasBinding);
            camera = new CameraEntry(layout, hasBinding, bytecode.IsEmpty ? Environment.TickCount64 + ShaderLookupRetryMs : 0);

            if (!cached)
            {
                var old = cameraOrder[nextCamera];
                if (old != 0)
                {
                    cameraLayouts.Remove(old);
                    ((ID3D11VertexShader*)old)->Release();
                }

                // Keep the COM identity alive while its layout is cached.
                shader->AddRef();
                cameraOrder[nextCamera] = key;
                nextCamera = (nextCamera + 1) % cameraOrder.Length;
            }

            cameraLayouts[key] = camera;
            return true;
        }
        finally
        {
            shader->Release();
        }
    }

    private int DrawActive(RenderDevice device, ID3D11DeviceContext* ctx, float mode)
    {
        var drawn = 0;
        lock (gate)
        {
            if (disposed || active.Count == 0)
                return 0;

            objectCb ??= GpuBuffer.CreateConstant(device, (uint)sizeof(ShadowObjectConstants.Data));
            var fallback = objectCb.Buffer;
            ID3D11Buffer* boundObject = null;
            for (var i = 0; i < active.Count; i++)
            {
                var item = active[i];
                if (item.Mesh is not { IndexCount: > 0 } mesh || mesh.Vb == null || mesh.Ib == null)
                    continue;

                objectConstants.Bind(device.Device, ctx, fallback, i, mode, item.World, ref boundObject);

                var vb = mesh.Vb;
                var stride = (uint)sizeof(Vertex3D);
                var offset = 0u;
                ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
                ctx->IASetIndexBuffer(mesh.Ib, mesh.IndexFormat, 0);
                ctx->DrawIndexed((uint)mesh.IndexCount, 0, 0);
                drawCallsThisFrame++;
                drawn++;
            }
        }

        return drawn;
    }

    private bool EnsureMatrixResources(RenderDevice device)
    {
        if (matrixSrv != null)
            return true;

        if (matrixBuffer == null)
        {
            var desc = new D3D11_BUFFER_DESC
            {
                ByteWidth = MatrixBufferSize,
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            };

            fixed (ID3D11Buffer** p = &matrixBuffer)
            {
                if (device.Device->CreateBuffer(&desc, null, p) < 0)
                    return false;
            }
        }

        if (matrixSrv == null)
        {
            var view = new D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
                ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_BUFFER,
            };
            view.Buffer.FirstElement = 0;
            view.Buffer.NumElements = MatrixBufferSize / 16;

            fixed (ID3D11ShaderResourceView** p = &matrixSrv)
            {
                if (device.Device->CreateShaderResourceView((ID3D11Resource*)matrixBuffer, &view, p) < 0)
                    return false;
            }
        }

        return true;
    }

    private void TraceOnce(RenderDevice device, ID3D11DeviceContext* ctx, float mode)
    {
        if (traceStaging == null)
        {
            var desc = new D3D11_BUFFER_DESC
            {
                ByteWidth = MatrixBufferSize,
                Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            };

            fixed (ID3D11Buffer** p = &traceStaging)
            {
                if (device.Device->CreateBuffer(&desc, null, p) < 0)
                    return;
            }
        }

        ctx->CopyResource((ID3D11Resource*)traceStaging, (ID3D11Resource*)matrixBuffer);

        D3D11_MAPPED_SUBRESOURCE mapped;
        if (ctx->Map((ID3D11Resource*)traceStaging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped) < 0 || mapped.pData == null)
            return;

        try
        {
            var rows = new Vector4[MatrixBufferSize / 16];
            var floats = new ReadOnlySpan<float>(mapped.pData, rows.Length * 4);
            for (var i = 0; i < rows.Length; i++)
                rows[i] = new Vector4(floats[i * 4], floats[(i * 4) + 1], floats[(i * 4) + 2], floats[(i * 4) + 3]);

            var world = Vector4.UnitW;
            lock (gate)
            {
                if (active.Count > 0)
                {
                    var m = active[0].World;
                    world = new Vector4(m.M41, m.M42, m.M43, 1f);
                }
            }

            var view = mode < 0.5f
                ? new Vector4(Dot(rows[0], world), Dot(rows[1], world), Dot(rows[2], world), 1f)
                : world;
            var clip = new Vector4(Dot(rows[3], view), Dot(rows[4], view), Dot(rows[5], view), Dot(rows[6], view));
            var ndc = clip.W != 0f ? new Vector3(clip.X / clip.W, clip.Y / clip.W, clip.Z / clip.W) : Vector3.Zero;

            var text = new System.Text.StringBuilder();
            text.AppendLine($"Draw3D shadow trace (mode {mode}):");
            for (var i = 0; i < rows.Length; i++)
                text.AppendLine($"  row{i}: {rows[i].X:F4} {rows[i].Y:F4} {rows[i].Z:F4} {rows[i].W:F4}");
            text.AppendLine($"  world {world.X:F2},{world.Y:F2},{world.Z:F2} -> view {view.X:F2},{view.Y:F2},{view.Z:F2} -> clip {clip.X:F2},{clip.Y:F2},{clip.Z:F2},{clip.W:F2} -> ndc {ndc.X:F3},{ndc.Y:F3},{ndc.Z:F3}");
            NoireLogger.LogInfo(text.ToString(), "[Draw3D] ");
        }
        finally
        {
            ctx->Unmap((ID3D11Resource*)traceStaging, 0);
        }
    }

    private static float Dot(Vector4 a, Vector4 b) => (a.X * b.X) + (a.Y * b.Y) + (a.Z * b.Z) + (a.W * b.W);

    private void CopyWindow(ID3D11DeviceContext* ctx, ID3D11Buffer* scratch, int sourceOffset, int destinationOffset, int size)
    {
        var box = new D3D11_BOX
        {
            left = (uint)sourceOffset,
            right = (uint)(sourceOffset + size),
            top = 0,
            bottom = 1,
            front = 0,
            back = 1,
        };
        ctx->CopySubresourceRegion((ID3D11Resource*)matrixBuffer, 0, (uint)destinationOffset, 0, 0, (ID3D11Resource*)scratch, 0, &box);
    }

    private ID3D11RasterizerState* CullNoneVariant(RenderDevice device, ID3D11RasterizerState* source)
    {
        for (var i = 0; i < cullCount; i++)
        {
            if (cullSources[i] == source)
                return cullVariants[i];
        }

        if (cullCount >= cullSources.Length)
            return null;

        var desc = default(D3D11_RASTERIZER_DESC);
        if (source != null)
        {
            source->GetDesc(&desc);
        }
        else
        {
            desc.FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID;
            desc.DepthClipEnable = 1;
        }

        desc.CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE;

        ID3D11RasterizerState* created = null;
        if (device.Device->CreateRasterizerState(&desc, &created) < 0 || created == null)
            return null;

        // A state reallocated at the same address would serve another map's bias.
        if (source != null)
            source->AddRef();

        cullSources[cullCount] = source;
        cullVariants[cullCount] = created;
        cullCount++;
        return created;
    }

    private ID3D11Buffer* AcquireScratch(RenderDevice device, int byteWidth)
    {
        for (var i = 0; i < scratchCount; i++)
        {
            if (scratchSizes[i] == byteWidth)
                return scratchPool[i];
        }

        if (scratchCount >= MaxScratchPool)
            return null;

        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = (uint)byteWidth,
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        };

        ID3D11Buffer* buffer = null;
        if (device.Device->CreateBuffer(&desc, null, &buffer) < 0 || buffer == null)
            return null;

        scratchPool[scratchCount] = buffer;
        scratchSizes[scratchCount] = byteWidth;
        scratchCount++;
        return buffer;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
                return;

            disposed = true;
            ClearQueues();
            objectConstants.Dispose();
            objectCb?.Dispose();
            objectCb = null;
        }

        foreach (var shader in cameraLayouts.Keys)
            ((ID3D11VertexShader*)shader)->Release();
        cameraLayouts.Clear();
        Array.Clear(cameraOrder);
        nextCamera = 0;

        if (matrixSrv != null) { matrixSrv->Release(); matrixSrv = null; }
        if (matrixBuffer != null) { matrixBuffer->Release(); matrixBuffer = null; }
        if (traceStaging != null) { traceStaging->Release(); traceStaging = null; }

        for (var i = 0; i < scratchCount; i++)
        {
            if (scratchPool[i] != null)
            {
                scratchPool[i]->Release();
                scratchPool[i] = null;
            }
        }

        scratchCount = 0;

        for (var i = 0; i < cullCount; i++)
        {
            if (cullSources[i] != null) { cullSources[i]->Release(); cullSources[i] = null; }
            if (cullVariants[i] != null) { cullVariants[i]->Release(); cullVariants[i] = null; }
        }

        cullCount = 0;
    }
}
