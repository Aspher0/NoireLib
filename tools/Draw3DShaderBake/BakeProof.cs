using NoireDraw3DDemoPlugin.Shaders;
using NoireLib.Draw3D.Core;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.DirectX.DirectX;

internal static unsafe class BakeProof
{
    internal static void VerifyAndWrite(IReadOnlyDictionary<string, string> sources, string output)
    {
        var entries = DemoShaderPack.Variants.Select(v => Compile(v, sources, stripDebug: true)).ToArray();
        var compiler = CompilerFingerprint.LoadedCompilerFingerprint()
            ?? throw new InvalidOperationException("The selected D3D compiler could not be identified.");
        using var buffer = new MemoryStream();
        DemoShaderPack.Write(buffer, compiler, entries);
        var bytes = buffer.ToArray();
        var pack = DemoShaderPack.Validate(bytes, compiler, sources, ShaderCompiler.Flags)
            ?? throw new InvalidOperationException("The generated Debug pack did not validate.");

        ComPtr<ID3D11Device> device = default;
        try
        {
            var hr = D3D11CreateDevice(null, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP, default, 0, null, 0, 7,
                device.GetAddressOf(), null, null);
            if (hr < 0)
                throw new InvalidOperationException($"WARP device initialization failed: {hr}");

            foreach (var variant in DemoShaderPack.Variants)
            {
                var source = DemoShaderPack.ExpandTwice(variant, sources);
                var fresh = Compile(variant, sources, stripDebug: false);
                if (!pack.TryGet(variant.Key, source, variant.Defines, variant.Instanced, true, false, out var pair)
                    || !Equivalent(pair.Vertex.Span, fresh.Vertex) || !Equivalent(pair.Pixel.Span, fresh.Pixel))
                    throw new InvalidOperationException($"Runtime-equivalent bytecode comparison failed: {variant.Key}");

                CheckObjects(device.Get(), variant, pair);
                Console.WriteLine($"{variant.Key}: executable chunks match, WARP VS/PS/layout OK");
            }
        }
        finally
        {
            device.Dispose();
        }

        File.WriteAllBytes(output, bytes);
        Console.WriteLine($"{bytes.Length} bytes, Debug flags {ShaderCompiler.Flags}, compiler SHA256 {Convert.ToHexString(compiler)}.");
    }

    private static DemoBakedEntry Compile(DemoShaderVariant variant, IReadOnlyDictionary<string, string> sources, bool stripDebug)
    {
        var source = DemoShaderPack.ExpandTwice(variant, sources);
        return new(variant.Key, DemoShaderPack.Fingerprint(variant, source, ShaderCompiler.Flags),
            CompileStage(variant, source, ShaderCompiler.VertexEntry, ShaderCompiler.VertexProfile, stripDebug),
            CompileStage(variant, source, ShaderCompiler.PixelEntry, ShaderCompiler.PixelProfile, stripDebug));
    }

    private static byte[] CompileStage(DemoShaderVariant variant, string source, string entry, string profile, bool stripDebug)
    {
        if (!ShaderCompiler.TryCompile(variant.Key, source, entry, profile, variant.Defines, out var blob, out var error))
            throw new InvalidOperationException(error);

        try
        {
            if (!stripDebug)
                return Copy(blob.Get());

            ComPtr<ID3DBlob> stripped = default;
            try
            {
                if (D3DStripShader(blob.Get()->GetBufferPointer(), blob.Get()->GetBufferSize(),
                    (uint)D3DCOMPILER_STRIP_FLAGS.D3DCOMPILER_STRIP_DEBUG_INFO, stripped.GetAddressOf()) < 0)
                    throw new InvalidOperationException($"Could not strip compiler debug metadata: {variant.Key}");

                return Copy(stripped.Get());
            }
            finally
            {
                stripped.Dispose();
            }
        }
        finally
        {
            blob.Dispose();
        }
    }

    private static byte[] Copy(ID3DBlob* blob) =>
        new ReadOnlySpan<byte>(blob->GetBufferPointer(), checked((int)blob->GetBufferSize())).ToArray();

    private static bool Equivalent(ReadOnlySpan<byte> baked, ReadOnlySpan<byte> fresh)
    {
        var left = ExecutableChunks(baked);
        var right = ExecutableChunks(fresh);
        return left.Count == right.Count && left.Zip(right).All(p => p.First.AsSpan().SequenceEqual(p.Second));
    }

    private static List<byte[]> ExecutableChunks(ReadOnlySpan<byte> container)
    {
        var chunks = new List<byte[]>();
        var count = BinaryPrimitives.ReadInt32LittleEndian(container[28..]);
        for (var i = 0; i < count; i++)
        {
            var offset = BinaryPrimitives.ReadInt32LittleEndian(container[(32 + i * 4)..]);
            if (container.Slice(offset, 4).SequenceEqual("SPDB"u8))
                continue;

            var size = BinaryPrimitives.ReadInt32LittleEndian(container[(offset + 4)..]);
            chunks.Add(container.Slice(offset, size + 8).ToArray());
        }

        return chunks;
    }

    private static void CheckObjects(ID3D11Device* device, DemoShaderVariant variant, in DemoShaderPair pair)
    {
        ComPtr<ID3D11VertexShader> vs = default;
        ComPtr<ID3D11PixelShader> ps = default;
        ComPtr<ID3D11InputLayout> layout = default;
        try
        {
            fixed (byte* vertex = pair.Vertex.Span)
            fixed (byte* pixel = pair.Pixel.Span)
            {
                if (device->CreateVertexShader(vertex, (nuint)pair.Vertex.Length, null, vs.GetAddressOf()) < 0
                    || device->CreatePixelShader(pixel, (nuint)pair.Pixel.Length, null, ps.GetAddressOf()) < 0
                    || !ShaderInputLayout.TryCreate(device, vertex, (nuint)pair.Vertex.Length, variant.Instanced,
                        positionOnly: false, layout.GetAddressOf()))
                    throw new InvalidOperationException($"WARP object creation failed: {variant.Key}");
            }
        }
        finally
        {
            layout.Dispose();
            ps.Dispose();
            vs.Dispose();
        }
    }
}
