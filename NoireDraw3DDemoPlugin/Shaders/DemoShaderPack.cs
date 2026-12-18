#if NOIRE_DRAW3D_DEMO_SHADER_PACK
using NoireLib.Draw3D.Core;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace NoireDraw3DDemoPlugin.Shaders;

internal readonly record struct DemoShaderVariant(string Key, string File, bool Instanced, IReadOnlyList<(string, string)> Defines);
internal readonly record struct DemoBakedEntry(string Key, byte[] Digest, byte[] Vertex, byte[] Pixel);
internal readonly record struct DemoShaderPair(ReadOnlyMemory<byte> Vertex, ReadOnlyMemory<byte> Pixel);

internal sealed class DemoShaderPack((DemoShaderVariant Variant, string Source, DemoShaderPair Pair)[] entries)
{
    internal const string Resource = "NoireDraw3DDemoPlugin.Shaders.DemoShaderPack";
    internal const int MaximumSize = 4 * 1024 * 1024;
    private const int HeaderSize = 45;
    private const int EntryHeaderSize = 41;
    private const int DigestSize = 32;
    private static ReadOnlySpan<byte> Magic => "N3DDEMO1"u8;

    public static IReadOnlyList<DemoShaderVariant> Variants { get; } = Array.AsReadOnly<DemoShaderVariant>(
    [
        new("Lit|-|I|O|-", "Lit.hlsl", true, [("LIT_INSTANCED", "1"), ("OPAQUE_DOMAIN", "1")]),
        new("Unlit|-|I|-|-", "Unlit.hlsl", true, [("UNLIT_INSTANCED", "1")]),
        new("Unlit|T|I|-|-", "Unlit.hlsl", true, [("UNLIT_TEXTURED", "1"), ("UNLIT_INSTANCED", "1")]),
        new("Lit|-|I|O|G", "Lit.hlsl", true, [("LIT_INSTANCED", "1"), ("OPAQUE_DOMAIN", "1"), ("GAME_LIT", "1")]),
        new("GroundDecal|-|-|-|-", "GroundDecal.hlsl", false, []),
        new("Unlit|-|-|-|-", "Unlit.hlsl", false, []),
        new("GroundDecal_Replay", "GroundDecal.hlsl", false, [("DECAL_REPLAY", "1")]),
        new("GroundDecal_Replay_T", "GroundDecal.hlsl", false, [("DECAL_REPLAY", "1"), ("DECAL_TEXTURED", "1")]),
        new("GroundDecal|-|-|-|G", "GroundDecal.hlsl", false, [("GAME_LIT", "1")]),
        new("GroundDecal|T|-|-|G", "GroundDecal.hlsl", false, [("DECAL_TEXTURED", "1"), ("GAME_LIT", "1")]),
    ]);

    public static string ExpandTwice(DemoShaderVariant variant, IReadOnlyDictionary<string, string> sources) =>
        ShaderCompiler.ExpandIncludes(ShaderCompiler.ExpandIncludes(sources[variant.File], sources), sources);

    public static byte[] Fingerprint(DemoShaderVariant variant, string source, uint flags)
    {
        var input = new StringBuilder().Append(CultureInfo.InvariantCulture,
            $"N3DDEMO1\0{variant.Key}\0{variant.File}\0{flags}\0{ShaderCompiler.VertexEntry}\0{ShaderCompiler.VertexProfile}\0{ShaderCompiler.PixelEntry}\0{ShaderCompiler.PixelProfile}\0{(variant.Instanced ? 1 : 0)}\0layout\0");
        foreach (var (name, value) in variant.Defines)
            input.Append(name).Append('\0').Append(value).Append('\0');
        input.Append('\0').Append(source);
        return SHA256.HashData(Encoding.UTF8.GetBytes(input.ToString()));
    }

    public bool TryGet(string key, string source, IReadOnlyList<(string, string)>? defines,
        bool instanced, bool createLayout, bool positionOnly, out DemoShaderPair pair)
    {
        pair = default;
        if (!createLayout || positionOnly)
            return false;

        foreach (var (variant, expectedSource, expectedPair) in entries)
        {
            if (key != variant.Key)
                continue;

            if (variant.Instanced != instanced || variant.Defines.Count != (defines?.Count ?? 0)
                || !string.Equals(source, expectedSource, StringComparison.Ordinal))
                return false;

            for (var i = 0; i < variant.Defines.Count; i++)
            {
                if (variant.Defines[i] != defines![i])
                    return false;
            }

            pair = expectedPair;
            return true;
        }

        return false;
    }

    public static DemoShaderPack? Validate(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> compiler,
        IReadOnlyDictionary<string, string> sources, uint flags)
    {
        if (bytes.Length < HeaderSize + DigestSize || bytes.Length > MaximumSize || !bytes[..Magic.Length].SequenceEqual(Magic)
            || compiler.Length != DigestSize || !bytes.Slice(8, DigestSize).SequenceEqual(compiler)
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes[40..]) != flags || bytes[44] != Variants.Count)
            return null;

        var payload = bytes[..^DigestSize];
        if (!SHA256.HashData(payload).AsSpan().SequenceEqual(bytes[^DigestSize..]))
            return null;

        var entries = new (DemoShaderVariant, string, DemoShaderPair)[Variants.Count];
        var remaining = payload[HeaderSize..];
        var expanded = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = 0;
        for (var i = 0; i < entries.Length; i++)
        {
            if (remaining.Length < EntryHeaderSize)
                return null;

            var index = remaining[0];
            if (index >= Variants.Count || (seen & (1 << index)) != 0)
                return null;

            var variant = Variants[index];
            if (!expanded.TryGetValue(variant.File, out var source))
            {
                source = ExpandTwice(variant, sources);
                expanded.Add(variant.File, source);
            }

            if (!remaining.Slice(1, DigestSize).SequenceEqual(Fingerprint(variant, source, flags)))
                return null;

            var vertexSize = BinaryPrimitives.ReadInt32LittleEndian(remaining[33..]);
            var pixelSize = BinaryPrimitives.ReadInt32LittleEndian(remaining[37..]);
            remaining = remaining[EntryHeaderSize..];
            if (vertexSize < 32 || pixelSize < 32 || (long)vertexSize + pixelSize > remaining.Length)
                return null;

            var vertex = remaining[..vertexSize];
            var pixel = remaining.Slice(vertexSize, pixelSize);
            if (!IsDxbc(vertex) || !IsDxbc(pixel))
                return null;

            entries[index] = (variant, source, new(vertex.ToArray(), pixel.ToArray()));
            seen |= 1 << index;
            remaining = remaining[(vertexSize + pixelSize)..];
        }

        return remaining.IsEmpty ? new DemoShaderPack(entries) : null;
    }

    private static bool IsDxbc(ReadOnlySpan<byte> bytes) =>
        bytes[..4].SequenceEqual("DXBC"u8) && BinaryPrimitives.ReadUInt32LittleEndian(bytes[24..]) == bytes.Length;

    public static void Write(Stream stream, byte[] compiler, IReadOnlyList<DemoBakedEntry> entries)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(compiler);
        writer.Write(ShaderCompiler.Flags);
        writer.Write(checked((byte)entries.Count));
        foreach (var entry in entries)
        {
            var index = 0;
            while (index < Variants.Count && entry.Key != Variants[index].Key)
                index++;

            writer.Write(checked((byte)index));
            writer.Write(entry.Digest);
            writer.Write(entry.Vertex.Length);
            writer.Write(entry.Pixel.Length);
            writer.Write(entry.Vertex);
            writer.Write(entry.Pixel);
        }

        writer.Flush();
        var payload = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        stream.Write(payload);
        stream.Write(SHA256.HashData(payload));
    }
}

internal sealed class DemoShaderPackGate
{
    internal sealed class Generation
    {
        private sealed record Result(DemoShaderPack? Pack);
        private Result? completed;
        public bool Completed => Volatile.Read(ref completed) != null;
        public DemoShaderPack? Ready => Volatile.Read(ref completed)?.Pack;
        public bool Complete(DemoShaderPack? pack) => Interlocked.CompareExchange(ref completed, new Result(pack), null) == null;
    }

    private Generation? active;

    public bool Completed => Volatile.Read(ref active)?.Completed ?? false;
    public DemoShaderPack? Ready => Volatile.Read(ref active)?.Ready;
    public bool IsCurrent(Generation generation) => ReferenceEquals(Volatile.Read(ref active), generation);

    public Generation? Begin()
    {
        var generation = new Generation();
        return Interlocked.CompareExchange(ref active, generation, null) == null ? generation : null;
    }

    public bool Complete(Generation generation, DemoShaderPack? pack) => IsCurrent(generation) && generation.Complete(pack);
    public void End() => Interlocked.Exchange(ref active, null);
}

#endif
