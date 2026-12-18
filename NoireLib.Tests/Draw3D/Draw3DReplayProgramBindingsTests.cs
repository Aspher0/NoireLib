using FluentAssertions;
using NoireLib.Draw3D.Core;
using System;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Xunit;
using static TerraFX.Interop.DirectX.DirectX;

namespace NoireLib.Tests;

/// <summary>Verifies private Replay shader binding elision against native dispatch and a software D3D11 device.</summary>
public unsafe class Draw3DReplayProgramBindingsTests
{
    private struct FakeContext
    {
        public void** VTable;
        public nint Vs;
        public nint Ps;
        public int VsCalls;
        public int PsCalls;
        public int OtherArguments;
    }

    [UnmanagedCallersOnly]
    private static void SetVertex(FakeContext* context, nint shader, void** classes, uint count)
    {
        context->Vs = shader;
        context->VsCalls++;
        if (classes != null || count != 0)
            context->OtherArguments++;
    }

    [UnmanagedCallersOnly]
    private static void SetPixel(FakeContext* context, nint shader, void** classes, uint count)
    {
        context->Ps = shader;
        context->PsCalls++;
        if (classes != null || count != 0)
            context->OtherArguments++;
    }

    [Fact]
    public void Bind_RepeatedProgramsAndAuxOverride_ElidesOnlyEqualStageSetters()
    {
        var table = stackalloc void*[12];
        table[9] = (delegate* unmanaged<FakeContext*, nint, void**, uint, void>)&SetPixel;
        table[11] = (delegate* unmanaged<FakeContext*, nint, void**, uint, void>)&SetVertex;
        var state = new FakeContext { VTable = table, Vs = 77, Ps = 88 };
        var ctx = (ID3D11DeviceContext*)&state;
        var bindings = new Recorder(optimized: true);

        bindings.Bind(ctx, null, null);
        (state.Vs, state.Ps, state.VsCalls, state.PsCalls).Should().Be(((nint)0, (nint)0, 1, 1), "unknown is not a known null shader");
        for (var i = 0; i < 64; i++)
            bindings.Bind(ctx, (ID3D11VertexShader*)11, (ID3D11PixelShader*)12);
        (state.Vs, state.Ps, state.VsCalls, state.PsCalls).Should().Be(((nint)11, (nint)12, 2, 2), "64 equal pairs need one set per stage, not 128 setters");

        bindings.Bind(ctx, (ID3D11VertexShader*)11, (ID3D11PixelShader*)13);
        (state.VsCalls, state.PsCalls).Should().Be((2, 3));
        bindings.Bind(ctx, (ID3D11VertexShader*)21, (ID3D11PixelShader*)13);
        (state.VsCalls, state.PsCalls).Should().Be((3, 3), "the previous attempt set its shaders even without a draw");

        ctx->VSSetShader((ID3D11VertexShader*)91, null, 0);
        ctx->PSSetShader((ID3D11PixelShader*)92, null, 0);
        bindings.Invalidate();
        bindings.Bind(ctx, (ID3D11VertexShader*)21, (ID3D11PixelShader*)13);
        (state.Vs, state.Ps, state.VsCalls, state.PsCalls).Should().Be(((nint)21, (nint)13, 5, 5));

        bindings = new Recorder(optimized: true);
        bindings.Bind(ctx, (ID3D11VertexShader*)21, (ID3D11PixelShader*)13);
        (state.VsCalls, state.PsCalls, state.OtherArguments).Should().Be((6, 6, 0), "the next command list never inherits a cached program");
    }

    [Fact]
    public void Bind_DeferredListsWithCopyAndAuxOverride_MatchesColorDepthAndStencil()
    {
        using var gpu = Surface.Create();
        var legacy = gpu.Render(optimized: false);
        var candidate = gpu.Render(optimized: true);
        candidate.Color.Should().Equal(legacy.Color);
        candidate.Depth.Should().Equal(legacy.Depth);
        candidate.Color.Should().Contain(b => b != 0);
        candidate.Depth.Should().Contain(b => b == 7, "the submitted fixture pass writes stencil reference seven");
    }

    private sealed class Recorder(bool optimized)
    {
        private ReplayProgramBindings programs;

        public void Bind(ID3D11DeviceContext* ctx, ID3D11VertexShader* vs, ID3D11PixelShader* ps)
        {
            if (optimized)
                programs.Bind(ctx, vs, ps);
            else
            {
                ctx->VSSetShader(vs, null, 0);
                ctx->PSSetShader(ps, null, 0);
            }
        }

        public void Invalidate() => programs.Invalidate();
    }

    private sealed class Surface : IDisposable
    {
        private const uint Size = 8;
        private ID3D11Device* device;
        private ID3D11DeviceContext* immediate;
        private ID3D11DeviceContext* deferred;
        private ID3D11Texture2D* color;
        private ID3D11Texture2D* copied;
        private ID3D11Texture2D* depth;
        private ID3D11RenderTargetView* target;
        private ID3D11DepthStencilView* depthTarget;
        private ID3D11DepthStencilState* depthState;
        private ID3D11BlendState* blend;
        private ID3D11RasterizerState* raster;
        private ID3D11VertexShader* vs;
        private ID3D11VertexShader* auxVs;
        private ID3D11PixelShader* red;
        private ID3D11PixelShader* blue;

        public static Surface Create()
        {
            var surface = new Surface();
            var feature = D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0;
            fixed (ID3D11Device** d = &surface.device)
            fixed (ID3D11DeviceContext** c = &surface.immediate)
            {
                if (D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP, HMODULE.NULL,
                    0, &feature, 1, 7, d, null, c) < 0 || surface.device == null)
                    Assert.Skip("No software Direct3D 11 device.");
            }

            try
            {
                surface.Initialize();
                return surface;
            }
            catch
            {
                surface.Dispose();
                throw;
            }
        }

        private void Initialize()
        {
            fixed (ID3D11DeviceContext** p = &deferred)
                ((int)device->CreateDeferredContext(0, p)).Should().BeGreaterThanOrEqualTo(0);
            color = Texture(DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET);
            copied = Texture(DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET);
            depth = Texture(DXGI_FORMAT.DXGI_FORMAT_D24_UNORM_S8_UINT, D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL);
            fixed (ID3D11RenderTargetView** p = &target)
                ((int)device->CreateRenderTargetView((ID3D11Resource*)color, null, p)).Should().BeGreaterThanOrEqualTo(0);
            fixed (ID3D11DepthStencilView** p = &depthTarget)
                ((int)device->CreateDepthStencilView((ID3D11Resource*)depth, null, p)).Should().BeGreaterThanOrEqualTo(0);

            var rs = new D3D11_RASTERIZER_DESC
            {
                FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID, CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE, DepthClipEnable = 1,
            };
            fixed (ID3D11RasterizerState** p = &raster)
                ((int)device->CreateRasterizerState(&rs, p)).Should().BeGreaterThanOrEqualTo(0);

            var stencil = new D3D11_DEPTH_STENCILOP_DESC
            {
                StencilFailOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
                StencilDepthFailOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
                StencilPassOp = D3D11_STENCIL_OP.D3D11_STENCIL_OP_REPLACE,
                StencilFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
            };
            var ds = new D3D11_DEPTH_STENCIL_DESC
            {
                DepthEnable = 1, DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL,
                DepthFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS, StencilEnable = 1,
                StencilReadMask = 255, StencilWriteMask = 255, FrontFace = stencil, BackFace = stencil,
            };
            fixed (ID3D11DepthStencilState** p = &depthState)
                ((int)device->CreateDepthStencilState(&ds, p)).Should().BeGreaterThanOrEqualTo(0);

            var bd = new D3D11_BLEND_DESC();
            bd.RenderTarget[0] = new D3D11_RENDER_TARGET_BLEND_DESC
            {
                BlendEnable = 1, SrcBlend = D3D11_BLEND.D3D11_BLEND_ONE, DestBlend = D3D11_BLEND.D3D11_BLEND_ONE,
                BlendOp = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD, SrcBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE,
                DestBlendAlpha = D3D11_BLEND.D3D11_BLEND_ONE, BlendOpAlpha = D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
                RenderTargetWriteMask = 15,
            };
            fixed (ID3D11BlendState** p = &blend)
                ((int)device->CreateBlendState(&bd, p)).Should().BeGreaterThanOrEqualTo(0);

            const string vertex = "float4 Main(uint i:SV_VertexID):SV_Position { return float4((i==2)?3:-1,(i==1)?3:-1,DEPTH,1); }";
            vs = Vertex(vertex.Replace("DEPTH", "0.25"));
            auxVs = Vertex(vertex.Replace("DEPTH", "0.75"));
            red = Pixel("float4 Main():SV_Target { return float4(0.125,0,0,0.125); }");
            blue = Pixel("float4 Main():SV_Target { return float4(0,0,0.125,0.125); }");
        }

        public (byte[] Color, byte[] Depth) Render(bool optimized)
        {
            var zero = stackalloc float[4] { 0, 0, 0, 0 };
            immediate->PSSetShader(blue, null, 0);
            for (var listIndex = 0; listIndex < 2; listIndex++)
            {
                var ctx = deferred;
                var bindings = new Recorder(optimized);
                var rtv = target;
                if (listIndex == 0)
                {
                    ctx->ClearRenderTargetView(rtv, zero);
                    ctx->ClearDepthStencilView(depthTarget, 3, 1, 0);
                }

                var vp = new D3D11_VIEWPORT { Width = Size, Height = Size, MaxDepth = 1 };
                ctx->RSSetState(raster);
                ctx->RSSetViewports(1, &vp);
                ctx->OMSetBlendState(blend, zero, uint.MaxValue);
                ctx->OMSetDepthStencilState(depthState, 7);
                ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                ctx->OMSetRenderTargets(1, &rtv, depthTarget);
                bindings.Bind(ctx, vs, red);
                ctx->Draw(3, 0);
                bindings.Bind(ctx, vs, red);
                ctx->Draw(3, 0);

                ctx->OMSetRenderTargets(0, null, null);
                ctx->CopyResource((ID3D11Resource*)copied, (ID3D11Resource*)color);
                ctx->OMSetRenderTargets(1, &rtv, depthTarget);
                bindings.Invalidate();
                ctx->VSSetShader(auxVs, null, 0);
                ctx->PSSetShader(blue, null, 0);
                ctx->Draw(3, 0);
                bindings.Bind(ctx, vs, red);
                ctx->Draw(3, 0);
                ctx->OMSetRenderTargets(0, null, null);

                ID3D11CommandList* list = null;
                ((int)ctx->FinishCommandList(0, &list)).Should().BeGreaterThanOrEqualTo(0);
                try
                {
                    immediate->ExecuteCommandList(list, 1);
                    ID3D11PixelShader* current = null;
                    immediate->PSGetShader(&current, null, null);
                    try
                    {
                        ((nint)current).Should().Be((nint)blue);
                    }
                    finally
                    {
                        ComPtrUtil.Release(ref current);
                    }
                }
                finally
                {
                    ComPtrUtil.Release(ref list);
                }
            }

            return ([.. Read(color), .. Read(copied)], Read(depth));
        }

        private ID3D11Texture2D* Texture(DXGI_FORMAT format, D3D11_BIND_FLAG flags)
        {
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = Size, Height = Size, MipLevels = 1, ArraySize = 1, Format = format,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 }, BindFlags = (uint)flags,
            };
            ID3D11Texture2D* created = null;
            ((int)device->CreateTexture2D(&desc, null, &created)).Should().BeGreaterThanOrEqualTo(0);
            return created;
        }

        private byte[] Read(ID3D11Texture2D* texture)
        {
            D3D11_TEXTURE2D_DESC desc;
            texture->GetDesc(&desc);
            desc.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
            ID3D11Texture2D* staging = null;
            ((int)device->CreateTexture2D(&desc, null, &staging)).Should().BeGreaterThanOrEqualTo(0);
            try
            {
                immediate->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)texture);
                D3D11_MAPPED_SUBRESOURCE mapped;
                ((int)immediate->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped)).Should().BeGreaterThanOrEqualTo(0);
                try
                {
                    var bytes = new byte[Size * Size * 4];
                    for (var row = 0; row < Size; row++)
                        new ReadOnlySpan<byte>((byte*)mapped.pData + row * mapped.RowPitch, (int)Size * 4)
                            .CopyTo(bytes.AsSpan(row * (int)Size * 4, (int)Size * 4));
                    return bytes;
                }
                finally
                {
                    immediate->Unmap((ID3D11Resource*)staging, 0);
                }
            }
            finally
            {
                ComPtrUtil.Release(ref staging);
            }
        }

        private ID3D11VertexShader* Vertex(string source)
        {
            ShaderCompiler.TryCompile("replay shader binder test VS", source, "Main", "vs_5_0", null,
                out var bytecode, out var error).Should().BeTrue(error);
            using (bytecode)
            {
                var blob = bytecode.Get();
                ID3D11VertexShader* shader = null;
                ((int)device->CreateVertexShader(blob->GetBufferPointer(), blob->GetBufferSize(), null, &shader)).Should().BeGreaterThanOrEqualTo(0);
                return shader;
            }
        }

        private ID3D11PixelShader* Pixel(string source)
        {
            ShaderCompiler.TryCompile("replay shader binder test PS", source, "Main", "ps_5_0", null,
                out var bytecode, out var error).Should().BeTrue(error);
            using (bytecode)
            {
                var blob = bytecode.Get();
                ID3D11PixelShader* shader = null;
                ((int)device->CreatePixelShader(blob->GetBufferPointer(), blob->GetBufferSize(), null, &shader)).Should().BeGreaterThanOrEqualTo(0);
                return shader;
            }
        }

        public void Dispose()
        {
            ComPtrUtil.Release(ref vs);
            ComPtrUtil.Release(ref auxVs);
            ComPtrUtil.Release(ref red);
            ComPtrUtil.Release(ref blue);
            ComPtrUtil.Release(ref target);
            ComPtrUtil.Release(ref depthTarget);
            ComPtrUtil.Release(ref depthState);
            ComPtrUtil.Release(ref blend);
            ComPtrUtil.Release(ref raster);
            ComPtrUtil.Release(ref color);
            ComPtrUtil.Release(ref copied);
            ComPtrUtil.Release(ref depth);
            ComPtrUtil.Release(ref deferred);
            ComPtrUtil.Release(ref immediate);
            ComPtrUtil.Release(ref device);
        }
    }
}
