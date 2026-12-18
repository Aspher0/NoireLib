using FluentAssertions;
using NoireLib.Draw3D.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using Xunit;
using static TerraFX.Interop.DirectX.DirectX;

namespace NoireLib.Tests;

/// <summary>
/// Runs the game's own point light shadow mask shaders, read from the archive, on a software device over a scene whose
/// shadow is known by ray casting: the maps drawn by Draw3D's depth shader, laid out by OmniShadowLayout from an index
/// table the device samples itself, and the constants GameLightInject fills. A mismatch is a Draw3D light shadowing what
/// it should light, or lighting what it should shadow.
/// </summary>
public unsafe class Draw3DGameShadowMaskTests
{
    private const int Size = 320;
    private const int TableSize = 32;
    private const int FaceSize = 512;
    private const float Range = 14f;

    private static readonly Vector3 Light = new(0.2f, 3f, 0.1f);

    private static readonly (Vector3 Min, Vector3 Max)[] Boxes =
    [
        (new(-8f, -0.2f, -8f), new(8f, 0f, 8f)),
        (new(-8f, 0f, -4.2f), new(8f, 7f, -4f)),
        (new(-4.2f, 0f, -8f), new(-4f, 7f, 8f)),
        (new(-0.5f, 0.8f, -0.4f), new(0.3f, 1.4f, 0.4f)),
        (new(1.2f, 0f, -1.5f), new(1.6f, 4.5f, -1.1f)),
    ];

    private static readonly Vector3[] Tetrahedron =
    [
        Vector3.Normalize(new Vector3(1f, 1f, 1f)),
        Vector3.Normalize(new Vector3(1f, -1f, -1f)),
        Vector3.Normalize(new Vector3(-1f, 1f, -1f)),
        Vector3.Normalize(new Vector3(-1f, -1f, 1f)),
    ];

    [Fact]
    public void IndexTable_IsSampledAtTheDirectionCubeDirectionNames()
    {
        using var gpu = Gpu.TryCreate();
        if (gpu == null)
            Assert.Skip("No software Direct3D 11 device.");

        var faces = TetrahedronTable();
        var directions = new Vector4[faces.Length];
        for (var cube = 0; cube < 6; cube++)
        {
            for (var y = 0; y < TableSize; y++)
            {
                for (var x = 0; x < TableSize; x++)
                {
                    var d = OmniShadowLayout.CubeDirection(cube, (x + 0.5f) / TableSize, (y + 0.5f) / TableSize);
                    directions[((cube * TableSize) + y) * TableSize + x] = new Vector4(d, 0f);
                }
            }
        }

        var sampled = gpu.SampleTable(directions);
        var wrong = 0;
        for (var i = 0; i < faces.Length; i++)
        {
            if ((int)(sampled[i] + 0.1f) != faces[i])
                wrong++;
        }

        wrong.Should().Be(0);
    }

    [Fact]
    public void GameMaskShaders_ShadowExactlyWhatTheCastersHide()
    {
        var game = GameDataFixture.TryOpen();
        if (game == null)
            Assert.Skip("No game installation found.");

        var shpk = game.GetFile("shader/sm5/shpk/pointlighting.shpk");
        if (shpk == null)
            Assert.Skip("pointlighting.shpk not found.");

        using var gpu = Gpu.TryCreate();
        if (gpu == null)
            Assert.Skip("No software Direct3D 11 device.");

        var shaders = MaskShaders(gpu, shpk.Data);
        shaders.Should().NotBeEmpty("pointlighting holds the game's shadow mask shaders");

        var view = Matrix4x4.CreateLookAt(new Vector3(3.5f, 5f, 7f), new Vector3(-1f, 1.5f, -1.5f), Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(70f * MathF.PI / 180f, 1f, 0.1f, 100f);
        var scene = TraceScene(view, proj);
        var lit = 0;
        var considered = 0;
        for (var i = 0; i < scene.Expected.Length; i++)
        {
            if (!scene.Considered[i])
                continue;
            considered++;
            if (scene.Expected[i])
                lit++;
        }

        considered.Should().BeGreaterThan(Size * Size / 2);
        lit.Should().BeInRange(considered / 10, considered * 9 / 10, "the scene holds both light and shadow");

        var report = new StringBuilder();
        var failures = 0;
        foreach (var reversed in new[] { false, true })
        {
            var layout = OmniShadowLayout.FromIndexTable(TetrahedronTable(), TableSize, TableSize, FaceSize, reversed, out var failure)
                         ?? throw new InvalidOperationException(failure);
            using var maps = gpu.DrawShadowMap(layout, Light, Range);
            foreach (var (name, ps) in shaders)
            {
                var mask = gpu.RunMask(ps, layout, view, proj, scene, maps);
                var wrong = 0;
                for (var i = 0; i < mask.Length; i++)
                {
                    if (!scene.Considered[i])
                        continue;
                    if ((mask[i] > 0.5f) != scene.Expected[i])
                        wrong++;
                }

                var share = (float)wrong / considered;
                report.AppendLine($"{name} reversed={reversed}: {wrong} of {considered} wrong ({share:P2})");
                if (share > 0.001f)
                    failures++;
            }

        }

        failures.Should().Be(0, report.ToString());
    }

    // The game's mask shaders: single-target pixel shaders reading the omni maps and the index table, not the mask.
    private static List<(string Name, Gpu.Shader Ps)> MaskShaders(Gpu gpu, byte[] data)
    {
        var found = new List<(string, Gpu.Shader)>();
        var index = 0;
        for (var i = 0; i + 32 < data.Length; i++)
        {
            if (data[i] != 'D' || data[i + 1] != 'X' || data[i + 2] != 'B' || data[i + 3] != 'C')
                continue;

            var length = BitConverter.ToInt32(data, i + 24);
            if (length <= 0 || i + length > data.Length)
                continue;

            var blob = data.AsSpan(i, length).ToArray();
            var blobIndex = index++;
            i += length - 1;
            if (!Contains(blob, "g_SamplerOmniShadowIndexTable") || Contains(blob, "g_SamplerShadow."))
                continue;

            if (gpu.CreatePixelShader(blob) is { } shader)
                found.Add(($"blob {blobIndex:D3}", shader));
        }

        return found;
    }

    private static bool Contains(byte[] data, string text) => data.AsSpan().IndexOf(Encoding.ASCII.GetBytes(text)) >= 0;

    private static byte[] TetrahedronTable()
    {
        var faces = new byte[6 * TableSize * TableSize];
        for (var cube = 0; cube < 6; cube++)
        {
            for (var y = 0; y < TableSize; y++)
            {
                for (var x = 0; x < TableSize; x++)
                {
                    var direction = OmniShadowLayout.CubeDirection(cube, (x + 0.5f) / TableSize, (y + 0.5f) / TableSize);
                    var best = 0;
                    for (var face = 1; face < 4; face++)
                    {
                        if (Vector3.Dot(direction, Tetrahedron[face]) > Vector3.Dot(direction, Tetrahedron[best]))
                            best = face;
                    }

                    faces[((cube * TableSize) + y) * TableSize + x] = (byte)best;
                }
            }
        }

        return faces;
    }

    internal sealed class Scene
    {
        public required float[] Depth;
        public required Vector3[] Normal;
        public required bool[] Expected;
        public required bool[] Considered;
    }

    // Per pixel: the nearest box surface, its depth and normal, and whether the light reaches it. Pixels next to a
    // change of answer, or seeing nothing, are left out.
    private static Scene TraceScene(Matrix4x4 view, Matrix4x4 proj)
    {
        var viewProj = view * proj;
        Matrix4x4.Invert(viewProj, out var inverse);
        var depth = new float[Size * Size];
        var normal = new Vector3[Size * Size];
        var expected = new bool[Size * Size];
        var hit = new bool[Size * Size];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var ndc = new Vector2(((x + 0.5f) / Size * 2f) - 1f, 1f - ((y + 0.5f) / Size * 2f));
                var near = Unproject(inverse, ndc, 0f);
                var far = Unproject(inverse, ndc, 1f);
                var direction = Vector3.Normalize(far - near);
                var i = (y * Size) + x;
                depth[i] = 1f;
                if (!Cast(near, direction, float.MaxValue, out var t, out var n))
                    continue;

                var point = near + (direction * t);
                var clip = Vector4.Transform(new Vector4(point, 1f), viewProj);
                depth[i] = clip.Z / clip.W;
                normal[i] = n;
                hit[i] = true;
                var toLight = Light - point;
                var distance = toLight.Length();
                var start = point + (n * 1e-3f);
                expected[i] = Vector3.Dot(n, toLight) > 0f && !Cast(start, toLight / distance, distance, out _, out _);
            }
        }

        var considered = new bool[Size * Size];
        for (var y = 1; y < Size - 1; y++)
        {
            for (var x = 1; x < Size - 1; x++)
            {
                var i = (y * Size) + x;
                if (!hit[i])
                    continue;

                var same = true;
                for (var dy = -2; dy <= 2 && same; dy++)
                {
                    for (var dx = -2; dx <= 2 && same; dx++)
                    {
                        var px = Math.Clamp(x + dx, 0, Size - 1);
                        var py = Math.Clamp(y + dy, 0, Size - 1);
                        var j = (py * Size) + px;
                        same = hit[j] && expected[j] == expected[i] && normal[j] == normal[i];
                    }
                }

                considered[i] = same;
            }
        }

        return new Scene { Depth = depth, Normal = normal, Expected = expected, Considered = considered };
    }

    private static Vector3 Unproject(Matrix4x4 inverse, Vector2 ndc, float z)
    {
        var p = Vector4.Transform(new Vector4(ndc, z, 1f), inverse);
        return new Vector3(p.X, p.Y, p.Z) / p.W;
    }

    private static bool Cast(Vector3 origin, Vector3 direction, float maxT, out float nearest, out Vector3 normal)
    {
        nearest = maxT;
        normal = default;
        var any = false;
        foreach (var (min, max) in Boxes)
        {
            var tMin = 0f;
            var tMax = nearest;
            var entryAxis = -1;
            var entrySign = 0f;
            var inside = true;
            for (var axis = 0; axis < 3 && inside; axis++)
            {
                var o = origin[axis];
                var d = direction[axis];
                if (MathF.Abs(d) < 1e-9f)
                {
                    inside = o >= min[axis] && o <= max[axis];
                    continue;
                }

                var t0 = (min[axis] - o) / d;
                var t1 = (max[axis] - o) / d;
                var sign = -1f;
                if (t0 > t1)
                {
                    (t0, t1) = (t1, t0);
                    sign = 1f;
                }

                if (t0 > tMin)
                {
                    tMin = t0;
                    entryAxis = axis;
                    entrySign = sign;
                }

                tMax = MathF.Min(tMax, t1);
                inside = tMin <= tMax;
            }

            if (!inside || entryAxis < 0 || tMin >= nearest)
                continue;

            nearest = tMin;
            normal = default;
            normal[entryAxis] = entrySign;
            any = true;
        }

        return any;
    }

    // A software device and what the test draws with it.
    internal sealed class Gpu : IDisposable
    {
        internal sealed class Shader
        {
            public ID3D11PixelShader* Ps;
            public readonly Dictionary<string, uint> Bindings = new(StringComparer.Ordinal);
        }

        internal sealed class Maps : IDisposable
        {
            public ID3D11Texture2D* Texture;
            public ID3D11ShaderResourceView* Srv;
            public ID3D11ShaderResourceView* Table;
            public required Matrix4x4[] WorldToClip;
            public bool Reversed;

            public void Dispose()
            {
                Release(ref Srv);
                Release(ref Table);
                Release(ref Texture);
            }
        }

        private ID3D11Device* device;
        private ID3D11DeviceContext* ctx;
        private ID3D11VertexShader* fullscreen;
        private ID3D11VertexShader* depthVs;
        private ID3D11InputLayout* depthLayout;
        private readonly List<Shader> shaders = new();

        public static Gpu? TryCreate()
        {
            ID3D11Device* created = null;
            ID3D11DeviceContext* context = null;
            var level = D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0;
            var hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP, HMODULE.NULL, 0, &level, 1, 7, &created, null, &context);
            if (hr < 0 || created == null)
                return null;

            var gpu = new Gpu { device = created, ctx = context };
            const string fullscreenSource = "float4 vs(uint id : SV_VertexID) : SV_Position { float2 uv = float2((id << 1) & 2, id & 2); return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1); }";
            gpu.fullscreen = gpu.CreateVertexShader("Fullscreen", fullscreenSource, out _);
            gpu.depthVs = gpu.CreateVertexShader("LightShadowDepth", File.ReadAllText(RepoFile("NoireLib/Draw3D/Shaders/LightShadowDepth.hlsl")), out gpu.depthLayout);
            if (gpu.fullscreen == null || gpu.depthVs == null || gpu.depthLayout == null)
            {
                gpu.Dispose();
                return null;
            }

            return gpu;
        }

        private static string RepoFile(string relative)
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                var path = Path.Combine(dir.FullName, relative);
                if (File.Exists(path))
                    return path;
            }

            throw new FileNotFoundException(relative);
        }

        private ID3D11VertexShader* CreateVertexShader(string name, string source, out ID3D11InputLayout* layout)
        {
            layout = null;
            if (!ShaderCompiler.TryCompile(name, source, "vs", "vs_5_0", null, out var blob, out var error))
                throw new InvalidOperationException(error);

            try
            {
                ID3D11VertexShader* vs = null;
                device->CreateVertexShader(blob.Get()->GetBufferPointer(), blob.Get()->GetBufferSize(), null, &vs);
                if (name == "LightShadowDepth")
                {
                    var semantic = Encoding.ASCII.GetBytes("POSITION\0");
                    fixed (byte* s = semantic)
                    {
                        var element = new D3D11_INPUT_ELEMENT_DESC { SemanticName = (sbyte*)s, Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT };
                        ID3D11InputLayout* created = null;
                        device->CreateInputLayout(&element, 1, blob.Get()->GetBufferPointer(), blob.Get()->GetBufferSize(), &created);
                        layout = created;
                    }
                }

                return vs;
            }
            finally
            {
                blob.Dispose();
            }
        }

        public Shader? CreatePixelShader(byte[] blob)
        {
            fixed (byte* p = blob)
            {
                ID3D11ShaderReflection* reflection = null;
                var iid = IID.IID_ID3D11ShaderReflection;
                if (D3DReflect(p, (nuint)blob.Length, &iid, (void**)&reflection) < 0 || reflection == null)
                    return null;

                try
                {
                    D3D11_SHADER_DESC desc;
                    reflection->GetDesc(&desc);
                    if (((desc.Version >> 16) & 0xFFFF) != 0 || desc.OutputParameters != 1)
                        return null;

                    ID3D11PixelShader* ps = null;
                    if (device->CreatePixelShader(p, (nuint)blob.Length, null, &ps) < 0)
                        return null;

                    var shader = new Shader { Ps = ps };
                    for (var r = 0u; r < desc.BoundResources; r++)
                    {
                        D3D11_SHADER_INPUT_BIND_DESC bind;
                        reflection->GetResourceBindingDesc(r, &bind);
                        var name = new string(bind.Name);
                        shader.Bindings[name] = bind.BindPoint;
                    }

                    shaders.Add(shader);
                    return shader;
                }
                finally
                {
                    reflection->Release();
                }
            }
        }

        // The table sampled by the device at each direction: the face it names, g + 2b + 3a.
        public float[] SampleTable(Vector4[] directions)
        {
            const string source = "Texture2D<float4> Directions : register(t0); TextureCube<float4> Table : register(t1); SamplerState Point : register(s0);"
                + " float4 ps(float4 pos : SV_Position) : SV_Target { float3 d = Directions.Load(int3(pos.xy, 0)).xyz; return dot(Table.Sample(Point, d).gba, float3(1, 2, 3)); }";
            if (!ShaderCompiler.TryCompile("TableProbe", source, "ps", "ps_5_0", null, out var blob, out var error))
                throw new InvalidOperationException(error);

            ID3D11PixelShader* ps = null;
            device->CreatePixelShader(blob.Get()->GetBufferPointer(), blob.Get()->GetBufferSize(), null, &ps);
            blob.Dispose();

            var width = (uint)directions.Length;
            ID3D11Texture2D* dirTexture;
            fixed (Vector4* d = directions)
                dirTexture = CreateTexture(width, 1, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE, d, width * 16);
            ID3D11ShaderResourceView* dirSrv = null;
            device->CreateShaderResourceView((ID3D11Resource*)dirTexture, null, &dirSrv);
            var table = CreateTable();
            var target = CreateTexture(width, 1, DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT, D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET, null, 0);
            ID3D11RenderTargetView* rtv = null;
            device->CreateRenderTargetView((ID3D11Resource*)target, null, &rtv);
            var point = new D3D11_SAMPLER_DESC
            {
                Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_POINT,
                AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                MaxLOD = float.MaxValue,
            };
            ID3D11SamplerState* sampler = null;
            device->CreateSamplerState(&point, &sampler);

            var viewport = new D3D11_VIEWPORT { Width = width, Height = 1, MaxDepth = 1f };
            ctx->RSSetViewports(1, &viewport);
            ctx->OMSetRenderTargets(1, &rtv, null);
            ctx->IASetInputLayout(null);
            ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->VSSetShader(fullscreen, null, 0);
            ctx->PSSetShader(ps, null, 0);
            var srvs = stackalloc ID3D11ShaderResourceView*[2] { dirSrv, table };
            ctx->PSSetShaderResources(0, 2, srvs);
            ctx->PSSetSamplers(0, 1, &sampler);
            ctx->Draw(3, 0);
            var nulls = stackalloc ID3D11ShaderResourceView*[2];
            ctx->PSSetShaderResources(0, 2, nulls);
            ctx->OMSetRenderTargets(0, null, null);
            var result = Read(target);

            Release(ref rtv);
            Release(ref target);
            Release(ref sampler);
            Release(ref table);
            Release(ref dirSrv);
            Release(ref dirTexture);
            Release(ref ps);
            return result;
        }

        // The scene's boxes into each face of one atlas, as GameLightInject draws its casters.
        public Maps DrawShadowMap(OmniShadowLayout layout, Vector3 light, float range)
        {
            var size = (uint)layout.AtlasSize;
            var texture = CreateTexture(size, size, DXGI_FORMAT.DXGI_FORMAT_R32_TYPELESS, D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL | D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE, null, 0);
            var dsvDesc = new D3D11_DEPTH_STENCIL_VIEW_DESC { Format = DXGI_FORMAT.DXGI_FORMAT_D32_FLOAT, ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D };
            ID3D11DepthStencilView* dsv = null;
            device->CreateDepthStencilView((ID3D11Resource*)texture, &dsvDesc, &dsv);
            var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT, ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURE2D };
            srvDesc.Texture2D.MipLevels = 1;
            ID3D11ShaderResourceView* srv = null;
            device->CreateShaderResourceView((ID3D11Resource*)texture, &srvDesc, &srv);

            var vertices = new List<Vector3>();
            foreach (var (min, max) in Boxes)
                AddBox(vertices, min, max);

            ID3D11Buffer* vb;
            fixed (Vector3* v = vertices.ToArray())
                vb = CreateBuffer((uint)(vertices.Count * sizeof(Vector3)), D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER, v);

            var raster = new D3D11_RASTERIZER_DESC
            {
                FillMode = D3D11_FILL_MODE.D3D11_FILL_SOLID,
                CullMode = D3D11_CULL_MODE.D3D11_CULL_NONE,
                DepthClipEnable = 1,
                SlopeScaledDepthBias = layout.ReversedDepth ? -1.5f : 1.5f,
            };
            ID3D11RasterizerState* rasterState = null;
            device->CreateRasterizerState(&raster, &rasterState);
            var depthDesc = new D3D11_DEPTH_STENCIL_DESC
            {
                DepthEnable = 1,
                DepthWriteMask = D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL,
                DepthFunc = layout.ReversedDepth ? D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER : D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS,
            };
            ID3D11DepthStencilState* depthState = null;
            device->CreateDepthStencilState(&depthDesc, &depthState);
            var cb = CreateBuffer((uint)sizeof(Matrix4x4), D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, null);

            ctx->ClearDepthStencilView(dsv, (uint)D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH, layout.ClearDepth, 0);
            ctx->OMSetRenderTargets(0, null, dsv);
            ctx->RSSetState(rasterState);
            ctx->OMSetDepthStencilState(depthState, 0);
            ctx->IASetInputLayout(depthLayout);
            ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            uint stride = (uint)sizeof(Vector3), offset = 0;
            ctx->IASetVertexBuffers(0, 1, &vb, &stride, &offset);
            ctx->VSSetShader(depthVs, null, 0);
            ctx->PSSetShader(null, null, 0);
            ctx->VSSetConstantBuffers(0, 1, &cb);

            var worldToClip = new Matrix4x4[OmniShadowLayout.Faces];
            for (var face = 0; face < OmniShadowLayout.Faces; face++)
            {
                worldToClip[face] = Matrix4x4.CreateTranslation(-light) * layout.LightToClip(face, 0.05f, range);
                var viewport = layout.Viewport(face);
                ctx->RSSetViewports(1, &viewport);
                var transposed = Matrix4x4.Transpose(worldToClip[face]);
                ctx->UpdateSubresource((ID3D11Resource*)cb, 0, null, &transposed, 0, 0);
                ctx->Draw((uint)vertices.Count, 0);
            }

            ctx->OMSetRenderTargets(0, null, null);
            Release(ref dsv);
            Release(ref rasterState);
            Release(ref depthState);
            Release(ref cb);
            Release(ref vb);
            return new Maps { Texture = texture, Srv = srv, Table = CreateTable(), WorldToClip = worldToClip, Reversed = layout.ReversedDepth };
        }

        // The index table as the game keeps it: a cube whose texels hold their face as g + 2b + 3a.
        private ID3D11ShaderResourceView* CreateTable()
        {
            var faces = TetrahedronTable();
            var texels = new uint[faces.Length];
            for (var i = 0; i < faces.Length; i++)
            {
                texels[i] = faces[i] switch
                {
                    0 => 0x00000000u,
                    1 => 0x0000FF00u,
                    2 => 0x00FF0000u,
                    _ => 0xFF000000u,
                };
            }

            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = TableSize,
                Height = TableSize,
                MipLevels = 1,
                ArraySize = 6,
                Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
                MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_TEXTURECUBE,
            };
            var slices = stackalloc D3D11_SUBRESOURCE_DATA[6];
            ID3D11Texture2D* texture = null;
            fixed (uint* t = texels)
            {
                for (var s = 0; s < 6; s++)
                    slices[s] = new D3D11_SUBRESOURCE_DATA { pSysMem = t + (s * TableSize * TableSize), SysMemPitch = TableSize * 4 };
                device->CreateTexture2D(&desc, slices, &texture);
            }

            var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = desc.Format, ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURECUBE };
            srvDesc.TextureCube.MipLevels = 1;
            ID3D11ShaderResourceView* srv = null;
            device->CreateShaderResourceView((ID3D11Resource*)texture, &srvDesc, &srv);
            Release(ref texture);
            return srv;
        }

        // One mask shader over the screen, its inputs bound by name, as GameLightInject binds the game's template.
        public float[] RunMask(Shader shader, OmniShadowLayout layout, Matrix4x4 view, Matrix4x4 proj, Scene scene, Maps maps)
        {
            var gb0 = new Vector4[Size * Size];
            var ones = new Vector4[Size * Size];
            var zeros = new Vector4[Size * Size];
            for (var i = 0; i < gb0.Length; i++)
            {
                var n = scene.Normal[i];
                gb0[i] = new Vector4((n * 0.5f) + new Vector3(0.5f), 0f);
                ones[i] = Vector4.One;
            }

            var depth = Texture(scene.Depth, DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT, 4, out var depthTexture);
            var g0 = Texture(gb0, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 16, out var g0Texture);
            var g1 = Texture(ones, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 16, out var g1Texture);
            var g4 = Texture(zeros, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 16, out var g4Texture);

            var typeBytes = new byte[256 * 128];
            ID3D11Buffer* typeBuffer;
            fixed (byte* b = typeBytes)
            {
                var desc = new D3D11_BUFFER_DESC
                {
                    ByteWidth = (uint)typeBytes.Length,
                    Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
                    BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
                    MiscFlags = (uint)D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED,
                    StructureByteStride = 128,
                };
                var init = new D3D11_SUBRESOURCE_DATA { pSysMem = b };
                ID3D11Buffer* created = null;
                device->CreateBuffer(&desc, &init, &created);
                typeBuffer = created;
            }

            var typeSrvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC { Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN, ViewDimension = D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_BUFFER };
            typeSrvDesc.Buffer.NumElements = 256;
            ID3D11ShaderResourceView* typeSrv = null;
            device->CreateShaderResourceView((ID3D11Resource*)typeBuffer, &typeSrvDesc, &typeSrv);

            var common = stackalloc float[16];
            common[0] = 1f / Size;
            common[1] = 1f / Size;
            common[4] = 2f / Size;
            common[5] = -2f / Size;
            common[6] = -1f;
            common[7] = 1f;
            var commonCb = CreateBuffer(64, D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, common);

            var camera = default(CameraParameterData);
            GameLightInject.FillCamera(camera.Values, in view, in proj);
            var cameraCb = CreateBuffer((uint)sizeof(CameraParameterData), D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, &camera);

            var light = GameLightInject.Fill(new GameLightInject.Item(Light, Vector3.One, 1f, Range, 1f, true), in view);
            var lightCb = CreateBuffer((uint)sizeof(LightParamData), D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, &light);

            var drawParam = stackalloc float[4];
            var drawCb = CreateBuffer(16, D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, drawParam);

            var bias = stackalloc float[4] { 0.02f, 0.02f, 1f, 0f };
            var biasCb = CreateBuffer(16, D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, bias);

            Matrix4x4.Invert(view, out var inverseView);
            var omni = default(OmniShadowParamData);
            GameLightInject.FillOmni(omni.Values, layout, maps.WorldToClip, in inverseView);
            var omniCb = CreateBuffer((uint)sizeof(OmniShadowParamData), D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER, &omni);

            var point = new D3D11_SAMPLER_DESC
            {
                Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_POINT,
                AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
                MaxLOD = float.MaxValue,
            };
            ID3D11SamplerState* pointSampler = null;
            device->CreateSamplerState(&point, &pointSampler);
            var compare = point;
            compare.Filter = D3D11_FILTER.D3D11_FILTER_COMPARISON_MIN_MAG_LINEAR_MIP_POINT;
            compare.ComparisonFunc = maps.Reversed ? D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER_EQUAL : D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS_EQUAL;
            ID3D11SamplerState* compareSampler = null;
            device->CreateSamplerState(&compare, &compareSampler);

            var target = CreateTexture(Size, Size, DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT, D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET, null, 0);
            ID3D11RenderTargetView* rtv = null;
            device->CreateRenderTargetView((ID3D11Resource*)target, null, &rtv);
            var clear = stackalloc float[4] { 1f, 1f, 1f, 1f };
            ctx->ClearRenderTargetView(rtv, clear);

            var srvs = stackalloc ID3D11ShaderResourceView*[16];
            var samplers = stackalloc ID3D11SamplerState*[16];
            for (var s = 0; s < 16; s++)
                samplers[s] = pointSampler;

            void Srv(string name, ID3D11ShaderResourceView* view)
            {
                if (shader.Bindings.TryGetValue(name, out var slot))
                    srvs[slot] = view;
            }

            Srv("g_SamplerDepth.T", depth);
            Srv("g_ShaderTypeParameter", typeSrv);
            Srv("g_SamplerGBuffer.T", g0);
            Srv("g_SamplerGBuffer1.T", g1);
            Srv("g_SamplerGBuffer4.T", g4);
            Srv("g_SamplerOmniShadowStatic.T", maps.Srv);
            Srv("g_SamplerOmniShadowDynamic.T", maps.Srv);
            Srv("g_SamplerOmniShadowIndexTable.T", maps.Table);
            foreach (var name in new[] { "g_SamplerOmniShadowStatic.S", "g_SamplerOmniShadowDynamic.S" })
            {
                if (shader.Bindings.TryGetValue(name, out var slot))
                    samplers[slot] = compareSampler;
            }

            var cbs = stackalloc ID3D11Buffer*[8];
            void Cb(string name, ID3D11Buffer* buffer)
            {
                if (shader.Bindings.TryGetValue(name, out var slot))
                    cbs[slot] = buffer;
            }

            Cb("g_CommonParameter", commonCb);
            Cb("g_CameraParameter", cameraCb);
            Cb("g_LightParam", lightCb);
            Cb("g_LightDrawParam", drawCb);
            Cb("g_ShadowBiasParameter", biasCb);
            Cb("g_OmniShadowParam", omniCb);

            var viewport = new D3D11_VIEWPORT { Width = Size, Height = Size, MaxDepth = 1f };
            ctx->RSSetViewports(1, &viewport);
            ctx->RSSetState(null);
            ctx->OMSetDepthStencilState(null, 0);
            ctx->OMSetBlendState(null, null, 0xFFFFFFFF);
            ctx->OMSetRenderTargets(1, &rtv, null);
            ctx->IASetInputLayout(null);
            ctx->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
            ctx->VSSetShader(fullscreen, null, 0);
            ctx->PSSetShader(shader.Ps, null, 0);
            ctx->PSSetShaderResources(0, 16, srvs);
            ctx->PSSetSamplers(0, 16, samplers);
            ctx->PSSetConstantBuffers(0, 8, cbs);
            ctx->Draw(3, 0);

            var nulls = stackalloc ID3D11ShaderResourceView*[16];
            ctx->PSSetShaderResources(0, 16, nulls);
            ctx->OMSetRenderTargets(0, null, null);
            var result = Read(target);

            Release(ref rtv);
            Release(ref target);
            Release(ref pointSampler);
            Release(ref compareSampler);
            Release(ref commonCb);
            Release(ref cameraCb);
            Release(ref lightCb);
            Release(ref drawCb);
            Release(ref biasCb);
            Release(ref omniCb);
            Release(ref typeSrv);
            Release(ref typeBuffer);
            Release(ref depth);
            Release(ref g0);
            Release(ref g1);
            Release(ref g4);
            Release(ref depthTexture);
            Release(ref g0Texture);
            Release(ref g1Texture);
            Release(ref g4Texture);
            return result;
        }

        private ID3D11ShaderResourceView* Texture<T>(T[] data, DXGI_FORMAT format, uint texelBytes, out ID3D11Texture2D* texture)
            where T : unmanaged
        {
            fixed (T* p = data)
                texture = CreateTexture(Size, Size, format, D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE, p, Size * texelBytes);

            ID3D11ShaderResourceView* srv = null;
            device->CreateShaderResourceView((ID3D11Resource*)texture, null, &srv);
            return srv;
        }

        private ID3D11Texture2D* CreateTexture(uint width, uint height, DXGI_FORMAT format, D3D11_BIND_FLAG bind, void* data, uint pitch)
        {
            var desc = new D3D11_TEXTURE2D_DESC
            {
                Width = width,
                Height = height,
                MipLevels = 1,
                ArraySize = 1,
                Format = format,
                SampleDesc = new DXGI_SAMPLE_DESC { Count = 1 },
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)bind,
            };
            var init = new D3D11_SUBRESOURCE_DATA { pSysMem = data, SysMemPitch = pitch };
            ID3D11Texture2D* texture = null;
            var hr = device->CreateTexture2D(&desc, data != null ? &init : null, &texture);
            if (hr < 0)
                throw new InvalidOperationException($"CreateTexture2D 0x{(int)hr:X8}");
            return texture;
        }

        private ID3D11Buffer* CreateBuffer(uint bytes, D3D11_BIND_FLAG bind, void* data)
        {
            var desc = new D3D11_BUFFER_DESC { ByteWidth = (bytes + 15u) & ~15u, Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT, BindFlags = (uint)bind };
            ID3D11Buffer* buffer = null;
            if (data != null && desc.ByteWidth != bytes)
            {
                var padded = new byte[desc.ByteWidth];
                new ReadOnlySpan<byte>(data, (int)bytes).CopyTo(padded);
                fixed (byte* p = padded)
                {
                    var init = new D3D11_SUBRESOURCE_DATA { pSysMem = p };
                    device->CreateBuffer(&desc, &init, &buffer);
                }
            }
            else
            {
                var init = new D3D11_SUBRESOURCE_DATA { pSysMem = data };
                device->CreateBuffer(&desc, data != null ? &init : null, &buffer);
            }

            return buffer;
        }

        private float[] Read(ID3D11Texture2D* texture)
        {
            D3D11_TEXTURE2D_DESC desc;
            texture->GetDesc(&desc);
            desc.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
            desc.BindFlags = 0;
            desc.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
            ID3D11Texture2D* staging = null;
            device->CreateTexture2D(&desc, null, &staging);
            ctx->CopyResource((ID3D11Resource*)staging, (ID3D11Resource*)texture);
            D3D11_MAPPED_SUBRESOURCE mapped;
            ctx->Map((ID3D11Resource*)staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped);
            var result = new float[desc.Width * desc.Height];
            for (var y = 0; y < desc.Height; y++)
            {
                var row = (float*)((byte*)mapped.pData + (y * mapped.RowPitch));
                for (var x = 0; x < desc.Width; x++)
                    result[(y * desc.Width) + x] = row[x];
            }

            ctx->Unmap((ID3D11Resource*)staging, 0);
            staging->Release();
            return result;
        }

        private static void AddBox(List<Vector3> into, Vector3 min, Vector3 max)
        {
            Vector3 C(int i) => new((i & 1) != 0 ? max.X : min.X, (i & 2) != 0 ? max.Y : min.Y, (i & 4) != 0 ? max.Z : min.Z);
            int[] quads = [0, 1, 3, 2, 4, 6, 7, 5, 0, 4, 5, 1, 2, 3, 7, 6, 0, 2, 6, 4, 1, 5, 7, 3];
            for (var q = 0; q < quads.Length; q += 4)
            {
                into.Add(C(quads[q]));
                into.Add(C(quads[q + 1]));
                into.Add(C(quads[q + 2]));
                into.Add(C(quads[q]));
                into.Add(C(quads[q + 2]));
                into.Add(C(quads[q + 3]));
            }
        }

        private static void Release<T>(ref T* p)
            where T : unmanaged, IUnknown.Interface
        {
            if (p != null)
                p->Release();
            p = null;
        }

        public void Dispose()
        {
            foreach (var shader in shaders)
                Release(ref shader.Ps);
            Release(ref fullscreen);
            Release(ref depthVs);
            Release(ref depthLayout);
            Release(ref ctx);
            Release(ref device);
        }
    }
}
