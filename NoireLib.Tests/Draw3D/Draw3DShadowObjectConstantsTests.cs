using FluentAssertions;
using NoireLib.Draw3D.Core;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Xunit;
using static TerraFX.Interop.DirectX.DirectX;

namespace NoireLib.Tests;

/// <summary>Compares shadow object constant reuse with the original depth path on a software D3D11 device.</summary>
public unsafe class Draw3DShadowObjectConstantsTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LegacyConstants
    {
        public Matrix4x4 World;
        public Vector4 Mode;
    }

    [Theory]
    [InlineData(2, 4, 6)]
    [InlineData(1, 5, 6)]
    [InlineData(0, 6, 3)]
    public void Bind_ActiveIndexModeAndGeneration_PreservesAtlas(int poolCapacity, int updates, int binds)
    {
        using var gpu = Surface.Create(poolCapacity);
        var legacyA = gpu.Draw(false, 0.21f, out _, out _);
        var candidateA = gpu.Draw(true, 0.21f, out var updatesA, out var bindsA);
        var legacyB = gpu.Draw(false, 0.37f, out _, out _);
        var candidateB = gpu.Draw(true, 0.37f, out var updatesB, out var bindsB);

        candidateA.Should().Equal(legacyA);
        candidateB.Should().Equal(legacyB);
        legacyA.Should().NotEqual(legacyB, "the caster moved between active generations");
        legacyA.Should().Contain(depth => depth != ushort.MaxValue, "the real depth shader drew the shared mesh");
        legacyA[8 * Surface.Width + 6].Should().NotBe(legacyA[8 * Surface.Width + Surface.Tile + 6],
            "the reflected view adds camera depth but direct VP does not");
        updatesA.Should().Be(updates);
        updatesB.Should().Be(updates);
        bindsA.Should().Be(binds);
        bindsB.Should().Be(binds);
    }

    [Fact]
    public void Dispose_LeaseHeld_PreservesBufferUntilReleaseAndRejectsFutureWork()
    {
        using var gpu = Surface.Create(0);
        using var injector = new ShadowInject();
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var gate = typeof(ShadowInject).GetField("gate", fields)!.GetValue(injector)!;
        var constants = (ShadowObjectConstants)typeof(ShadowInject).GetField("objectConstants", fields)!.GetValue(injector)!;
        var pointer = gpu.Seed(constants);
        PooledBuffer(constants).Should().Be(pointer);

        var teardown = new Thread(injector.Dispose) { IsBackground = true };
        nint held;
        lock (gate)
        {
            teardown.Start();
            SpinWait.SpinUntil(() => (teardown.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0, 3000)
                .Should().BeTrue("the disposal thread reached the held draw lease");
            held = PooledBuffer(constants);
        }

        teardown.Join(3000).Should().BeTrue();
        held.Should().Be(pointer, "the native constant buffer remains owned until the active drawing lease ends");
        PooledBuffer(constants).Should().Be(0);
        injector.Enqueue(new ShadowInject.Item(null!, Matrix4x4.Identity));
        injector.OnFrameBoundary();
        injector.HasWork.Should().BeFalse("a stale callback cannot queue new work on the disposed injector");
        injector.Execute(null!, null!, null);
    }

    private static nint PooledBuffer(ShadowObjectConstants constants)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var entries = (System.Array)typeof(ShadowObjectConstants).GetField("entries", fields)!.GetValue(constants)!;
        var entry = entries.GetValue(0)!;
        var boxed = entry.GetType().GetField("Buffer")!.GetValue(entry);
        return boxed == null ? 0 : (nint)Pointer.Unbox(boxed);
    }

    private sealed class Surface : System.IDisposable
    {
        internal const int Tile = 16;
        internal const int Width = 3 * Tile;
        private const int Height = 16;
        private ID3D11Device* device;
        private ID3D11DeviceContext* context;
        private ID3D11Texture2D* atlas;
        private ID3D11Texture2D* staging;
        private ID3D11DepthStencilView* depth;
        private ID3D11RasterizerState* raster;
        private ID3D11Buffer* light;
        private ID3D11ShaderResourceView* lightSrv;
        private ID3D11Buffer* vertices;
        private ID3D11Buffer* indices;
        private ID3D11Buffer* legacyCb;
        private ID3D11Buffer* nativeSentinel;
        private ID3D11VertexShader* shader;
        private ID3D11InputLayout* layout;
        private readonly StateGuard guard = new();
        private readonly ShadowObjectConstants constants;

        private Surface(int capacity) => constants = new ShadowObjectConstants(capacity);

        internal static Surface Create(int capacity)
        {
            var surface = new Surface(capacity);
            var feature = D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0;
            fixed (ID3D11Device** d = &surface.device)
            fixed (ID3D11DeviceContext** c = &surface.context)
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
            var description = new D3D11_TEXTURE2D_DESC
            {
                Width = Width, Height = Height, MipLevels = 1, ArraySize = 1,
                Format = DXGI_FORMAT.DXGI_FORMAT_D16_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL,
            };
            fixed (ID3D11Texture2D** p = &atlas)
                ((int)device->CreateTexture2D(&description, null, p)).Should().BeGreaterThanOrEqualTo(0);
            fixed (ID3D11DepthStencilView** p = &depth)
                ((int)device->CreateDepthStencilView((ID3D11Resource*)atlas, null, p)).Should().BeGreaterThanOrEqualTo(0);
            description.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
            description.BindFlags = 0;
            description.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
            fixed (ID3D11Texture2D** p = &staging)
                ((int)device->CreateTexture2D(&description, null, p)).Should().BeGreaterThanOrEqualTo(0);

            var rasterDesc = new D3D11_RASTERIZER_DESC
            {
                CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
                FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
                DepthClipEnable = 1,
            };
            fixed (ID3D11RasterizerState** p = &raster)
                ((int)device->CreateRasterizerState(&rasterDesc, p)).Should().BeGreaterThanOrEqualTo(0);

            var points = stackalloc Vector3[3] { new(-0.3f, -0.75f, 0), new(-0.3f, 0.75f, 0), new(0.5f, 0, 0) };
            var triangles = stackalloc ushort[3] { 0, 1, 2 };
            vertices = Buffer(D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER, 3 * (uint)sizeof(Vector3), points);
            indices = Buffer(D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER, 3 * sizeof(ushort), triangles);
            legacyCb = Buffer(D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, (uint)sizeof(LegacyConstants), null);
            nativeSentinel = Buffer(D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, (uint)sizeof(LegacyConstants), null);

            var rows = stackalloc Vector4[7]
            {
                Vector4.UnitX, Vector4.UnitY, new(0, 0, 1, 0.125f),
                Vector4.UnitX, Vector4.UnitY, Vector4.UnitZ, Vector4.UnitW,
            };
            light = Buffer(D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE, 7 * (uint)sizeof(Vector4), rows);
            var view = new D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
                ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_BUFFER,
            };
            view.Buffer.NumElements = 7;
            fixed (ID3D11ShaderResourceView** p = &lightSrv)
                ((int)device->CreateShaderResourceView((ID3D11Resource*)light, &view, p)).Should().BeGreaterThanOrEqualTo(0);

            var assembly = typeof(ShadowInject).Assembly;
            var name = assembly.GetManifestResourceNames().Single(n => n.EndsWith(".ShadowDepth.hlsl", System.StringComparison.Ordinal));
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            ShaderCompiler.TryCompile("native shadow test", reader.ReadToEnd(), "vs", "vs_5_0", null,
                out var bytecode, out var error).Should().BeTrue(error);
            using (bytecode)
            {
                var blob = bytecode.Get();
                fixed (ID3D11VertexShader** p = &shader)
                    ((int)device->CreateVertexShader(blob->GetBufferPointer(), blob->GetBufferSize(), null, p)).Should().BeGreaterThanOrEqualTo(0);
                fixed (byte* semantic = "POSITION\0"u8)
                fixed (ID3D11InputLayout** p = &layout)
                {
                    var input = new D3D11_INPUT_ELEMENT_DESC
                    {
                        SemanticName = (sbyte*)semantic,
                        Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT,
                        InputSlotClass = D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_VERTEX_DATA,
                    };
                    ((int)device->CreateInputLayout(&input, 1, blob->GetBufferPointer(), blob->GetBufferSize(), p)).Should().BeGreaterThanOrEqualTo(0);
                }
            }
        }

        private ID3D11Buffer* Buffer(D3D11_BIND_FLAG flag, uint bytes, void* data)
        {
            var desc = new D3D11_BUFFER_DESC
            {
                ByteWidth = bytes,
                Usage = data == null ? D3D11_USAGE.D3D11_USAGE_DEFAULT : D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
                BindFlags = (uint)flag,
            };
            var initial = new D3D11_SUBRESOURCE_DATA { pSysMem = data };
            ID3D11Buffer* buffer;
            ((int)device->CreateBuffer(&desc, data == null ? null : &initial, &buffer)).Should().BeGreaterThanOrEqualTo(0);
            return buffer;
        }

        internal nint Seed(ShadowObjectConstants constants)
        {
            ID3D11Buffer* bound = null;
            constants.BeginFrame();
            constants.Bind(device, context, legacyCb, 0, 0f, Matrix4x4.Identity, ref bound);
            ((nint)bound).Should().NotBe((nint)legacyCb);
            ID3D11Buffer* unbind = null;
            context->VSSetConstantBuffers(1, 1, &unbind);
            return (nint)bound;
        }

        internal ushort[] Draw(bool reuse, float movedZ, out int updates, out int binds)
        {
            updates = binds = 0;
            if (reuse)
                constants.BeginFrame();
            context->OMSetRenderTargets(0, null, depth);
            context->ClearDepthStencilView(depth, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, 1f, 0);
            var sentinel = nativeSentinel;
            context->VSSetConstantBuffers(1, 1, &sentinel);
            for (var group = 0; group < 3; group++)
            {
                var mode = group == 1 ? 1f : 0f;
                var viewport = new D3D11_VIEWPORT { TopLeftX = group * Tile, Width = Tile, Height = Height, MaxDepth = 1f };
                context->RSSetViewports(1, &viewport);
                guard.Capture(context);
                try
                {
                    context->VSSetShader(shader, null, 0);
                    var srv = lightSrv;
                    context->VSSetShaderResources(0, 1, &srv);
                    context->RSSetState(raster);
                    context->IASetInputLayout(layout);
                    context->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
                    var vertex = vertices;
                    var stride = (uint)sizeof(Vector3);
                    var offset = 0u;
                    context->IASetVertexBuffers(0, 1, &vertex, &stride, &offset);
                    context->IASetIndexBuffer(indices, DXGI_FORMAT.DXGI_FORMAT_R16_UINT, 0);
                    if (!reuse)
                    {
                        var cb = legacyCb;
                        context->VSSetConstantBuffers(1, 1, &cb);
                        binds++;
                    }
                    ID3D11Buffer* boundObject = null;

                    for (var caster = 0; caster < 2; caster++)
                    {
                        var world = Matrix4x4.CreateScale(0.65f) * Matrix4x4.CreateTranslation(
                            caster == 0 ? -0.37f : 0.37f, 0f, caster == 0 ? movedZ : 0.65f);
                        if (reuse)
                        {
                            constants.Bind(device, context, legacyCb, caster, mode, in world, ref boundObject);
                        }
                        else
                        {
                            var data = new LegacyConstants { World = Matrix4x4.Transpose(world), Mode = new Vector4(mode, 0, 0, 0) };
                            context->UpdateSubresource((ID3D11Resource*)legacyCb, 0, null, &data, 0, 0);
                            updates++;
                        }
                        context->DrawIndexed(3, 0, 0);
                    }
                }
                finally
                {
                    guard.Restore(context);
                }

                ID3D11Buffer* restored;
                context->VSGetConstantBuffers(1, 1, &restored);
                try
                {
                    ((nint)restored).Should().Be((nint)nativeSentinel);
                }
                finally
                {
                    ComPtrUtil.Release(ref restored);
                }
            }

            if (reuse)
            {
                updates = constants.Uploads;
                binds = constants.Binds;
            }

            context->OMSetRenderTargets(0, null, null);
            context->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)atlas);
            D3D11_MAPPED_SUBRESOURCE mapped;
            ((int)context->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped)).Should().BeGreaterThanOrEqualTo(0);
            try
            {
                var pixels = new ushort[Width * Height];
                for (var y = 0; y < Height; y++)
                {
                    var row = (ushort*)((byte*)mapped.pData + (y * mapped.RowPitch));
                    for (var x = 0; x < Width; x++)
                        pixels[y * Width + x] = row[x];
                }
                return pixels;
            }
            finally
            {
                context->Unmap((ID3D11Resource*)staging, 0);
            }
        }

        public void Dispose()
        {
            constants.Dispose();
            ComPtrUtil.Release(ref layout);
            ComPtrUtil.Release(ref shader);
            ComPtrUtil.Release(ref nativeSentinel);
            ComPtrUtil.Release(ref legacyCb);
            ComPtrUtil.Release(ref indices);
            ComPtrUtil.Release(ref vertices);
            ComPtrUtil.Release(ref lightSrv);
            ComPtrUtil.Release(ref light);
            ComPtrUtil.Release(ref raster);
            ComPtrUtil.Release(ref depth);
            ComPtrUtil.Release(ref staging);
            ComPtrUtil.Release(ref atlas);
            ComPtrUtil.Release(ref context);
            ComPtrUtil.Release(ref device);
        }
    }
}
