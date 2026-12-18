using FluentAssertions;
using NoireLib.Draw3D.Core;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Xunit;
using static TerraFX.Interop.DirectX.DirectX;

namespace NoireLib.Tests;

/// <summary>Verifies game point-light accounting against the render targets bound to a software device.</summary>
public unsafe class Draw3DPointLightCaptureTests
{
    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(1, 0, 1)]
    [InlineData(2, 0, 1)]
    [InlineData(3, 1, 0)]
    [InlineData(4, 0, 0)]
    [InlineData(7, 1, 0)]
    public void OnDraw_RejectedPointPass_AccountsFirstTwoSlotsWithOneNativeQuery(int slots, int lights, int masks)
    {
        using var gpu = new Surface();
        using var capture = gpu.OpenCapture();
        gpu.OpenGBuffer(capture);
        gpu.BindSmallTargets(slots);

        var queries = gpu.ObserveTargets(capture);

        queries.Should().Be((0, 1));
        capture.Records.Length.Should().Be(0);
        CloseFrame(capture);
        capture.PointLightDrawsLastFrame.Should().Be(lights);
        capture.ShadowMaskDrawsLastFrame.Should().Be(masks);
    }

    [Fact]
    public void OnDraw_AcceptedPointPass_KeepsRecordMetadataAndCounts()
    {
        using var gpu = new Surface();
        using var capture = gpu.OpenCapture();
        gpu.OpenGBuffer(capture);
        gpu.BindFullTarget();

        capture.OnDraw(gpu.Context, new GameDrawCapture.DrawArgs { Count = 21 });

        capture.Records.Length.Should().Be(1);
        var record = capture.Records[0];
        record.Package.Should().Be(GameShaderIdentity.PointLighting);
        record.Args.Count.Should().Be(21u);
        record.TargetCount.Should().Be(1);
        record.Targets[0].Width.Should().Be(8u);
        CloseFrame(capture);
        capture.ShadowMaskDrawsLastFrame.Should().Be(1);
    }

    [Fact]
    public void OnDraw_FirstPointPassOfNewStamp_RetainsAccountingBeforeRollover()
    {
        using var gpu = new Surface();
        using var capture = gpu.OpenCapture();
        gpu.BindSmallTargets(3);
        capture.FrameStamp++;

        capture.OnDraw(gpu.Context, default);

        capture.PointLightDrawsLastFrame.Should().Be(1);
        capture.Records.Length.Should().Be(1);
        CloseFrame(capture);
        capture.PointLightDrawsLastFrame.Should().Be(0);
    }

    [Theory]
    [InlineData(GameDrawCapture.InitialRecords, 1)]
    [InlineData(GameDrawCapture.MaxRecords, 0)]
    public void OnDraw_FullRecordArray_UsesStandaloneAccountingBeforeGrowthOrOverflow(int count, int snapshots)
    {
        using var gpu = new Surface();
        using var capture = gpu.OpenCapture();
        gpu.OpenGBuffer(capture);
        for (var i = 0; i < count; i++)
            capture.OnCopy(1, 2);
        gpu.BindSmallTargets(3);

        var queries = gpu.ObserveTargets(capture);

        queries.Should().Be((1, snapshots));
        capture.Records.Length.Should().Be(count);
        CloseFrame(capture);
        capture.PointLightDrawsLastFrame.Should().Be(1);
        capture.OverflowLastFrame.Should().Be(1 - snapshots);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnDraw_ShaderUnboundOrUnknown_DoesNotQueryTargets(bool shaderBound)
    {
        using var gpu = new Surface();
        using var capture = gpu.OpenCapture(known: false);
        if (!shaderBound)
            gpu.Context->PSSetShader(null, null, 0);

        gpu.ObserveTargets(capture).Should().Be((0, 0));

        CloseFrame(capture);
        capture.PointLightDrawsLastFrame.Should().Be(0);
        capture.ShadowMaskDrawsLastFrame.Should().Be(0);
    }

    private static void CloseFrame(GameDrawCapture capture)
    {
        capture.FrameStamp++;
        var color = stackalloc float[4] { 0, 0, 0, 0 };
        capture.OnClear(1, color);
    }

    private struct ObservedContext
    {
        private const int PsGetShaderSlot = 74;
        private const int OmGetRenderTargetsSlot = 89;

        public void** VTable;
        public ID3D11DeviceContext* Original;
        public int CountQueries;
        public int SnapshotQueries;

        public static (int Standalone, int Snapshot) Observe(ID3D11DeviceContext* original, GameDrawCapture capture)
        {
            var vtable = stackalloc void*[OmGetRenderTargetsSlot + 1];
            new Span<nint>(vtable, OmGetRenderTargetsSlot + 1).Clear();
            vtable[PsGetShaderSlot] = (delegate* unmanaged[MemberFunction]<ObservedContext*, ID3D11PixelShader**, ID3D11ClassInstance**, uint*, void>)&GetPixelShader;
            vtable[OmGetRenderTargetsSlot] = (delegate* unmanaged[MemberFunction]<ObservedContext*, uint, ID3D11RenderTargetView**, ID3D11DepthStencilView**, void>)&GetTargets;
            var observer = new ObservedContext { VTable = vtable, Original = original };
            capture.OnDraw((ID3D11DeviceContext*)&observer, default);
            return (observer.CountQueries, observer.SnapshotQueries);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvMemberFunction)])]
        private static void GetPixelShader(ObservedContext* self, ID3D11PixelShader** shader, ID3D11ClassInstance** classes, uint* count)
            => self->Original->PSGetShader(shader, classes, count);

        [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvMemberFunction)])]
        private static void GetTargets(ObservedContext* self, uint count, ID3D11RenderTargetView** views, ID3D11DepthStencilView** depth)
        {
            if (count == 2 && depth == null)
                self->CountQueries++;
            else
                self->SnapshotQueries++;
            self->Original->OMGetRenderTargets(count, views, depth);
        }
    }

    private sealed class Surface : IDisposable
    {
        private ComPtr<ID3D11Device> device;
        private ComPtr<ID3D11DeviceContext> context;
        private ComPtr<ID3D11PixelShader> shader;
        private ComPtr<ID3D11RenderTargetView> large;
        private ComPtr<ID3D11DepthStencilView> depth;
        private ComPtr<ID3D11RenderTargetView> first;
        private ComPtr<ID3D11RenderTargetView> second;
        private ComPtr<ID3D11RenderTargetView> third;

        public ID3D11DeviceContext* Context => context.Get();

        public Surface()
        {
            var level = D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0;
            var hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP, HMODULE.NULL,
                0, &level, 1, 7, device.GetAddressOf(), null, context.GetAddressOf());
            if (hr < 0)
                Assert.Skip("No software Direct3D 11 device.");

            try
            {
                const string Source = "float4 ps() : SV_Target { return float4(1, 1, 1, 1); }";
                ShaderCompiler.TryCompile("PointCaptureTest", Source, "ps", "ps_5_0", null, out var bytecode, out var error)
                    .Should().BeTrue(error);
                using (bytecode)
                {
                    var blob = bytecode.Get();
                    ((int)device.Get()->CreatePixelShader(blob->GetBufferPointer(), blob->GetBufferSize(), null, shader.GetAddressOf()))
                        .Should().BeGreaterThanOrEqualTo(0);
                }

                CreateTarget(8, large.GetAddressOf());
                CreateTarget(4, first.GetAddressOf());
                CreateTarget(4, second.GetAddressOf());
                CreateTarget(4, third.GetAddressOf());
                using var depthTexture = CreateTexture(8, DXGI_FORMAT.DXGI_FORMAT_D32_FLOAT, D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL);
                ((int)device.Get()->CreateDepthStencilView((ID3D11Resource*)depthTexture.Get(), null, depth.GetAddressOf()))
                    .Should().BeGreaterThanOrEqualTo(0);
                Context->PSSetShader(shader.Get(), null, 0);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public GameDrawCapture OpenCapture(bool known = true)
        {
            var identity = new GameShaderIdentity();
            if (known)
            {
                var entries = new Dictionary<nint, GameShaderIdentity.Entry>
                {
                    [(nint)shader.Get()] = new(GameShaderIdentity.PointLighting, 0),
                };
                typeof(GameShaderIdentity).GetField("map", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(identity, entries);
            }

            return new GameDrawCapture(identity);
        }

        public void OpenGBuffer(GameDrawCapture capture)
        {
            var v = large.Get();
            var views = stackalloc ID3D11RenderTargetView*[5] { v, v, v, v, v };
            capture.OnGBufferBind(5, (nint)views, (nint)depth.Get());
        }

        public void BindSmallTargets(int slots)
        {
            var views = stackalloc ID3D11RenderTargetView*[3]
            {
                (slots & 1) != 0 ? first.Get() : null,
                (slots & 2) != 0 ? second.Get() : null,
                (slots & 4) != 0 ? third.Get() : null,
            };
            Context->OMSetRenderTargets(3, views, null);
        }

        public void BindFullTarget()
        {
            var v = large.Get();
            Context->OMSetRenderTargets(1, &v, depth.Get());
        }

        public (int Standalone, int Snapshot) ObserveTargets(GameDrawCapture capture) => ObservedContext.Observe(Context, capture);

        private void CreateTarget(uint size, ID3D11RenderTargetView** view)
        {
            using var texture = CreateTexture(size, DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM, D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET);
            ((int)device.Get()->CreateRenderTargetView((ID3D11Resource*)texture.Get(), null, view)).Should().BeGreaterThanOrEqualTo(0);
        }

        private ComPtr<ID3D11Texture2D> CreateTexture(uint size, DXGI_FORMAT format, D3D11_BIND_FLAG bind)
        {
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = size,
                Height = size,
                MipLevels = 1,
                ArraySize = 1,
                Format = format,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                BindFlags = (uint)bind,
            };
            ComPtr<ID3D11Texture2D> texture = default;
            ((int)device.Get()->CreateTexture2D(&desc, null, texture.GetAddressOf())).Should().BeGreaterThanOrEqualTo(0);
            return texture;
        }

        public void Dispose()
        {
            context.Dispose();
            shader.Dispose();
            large.Dispose();
            depth.Dispose();
            first.Dispose();
            second.Dispose();
            third.Dispose();
            device.Dispose();
        }
    }
}
