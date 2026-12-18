using NoireDraw3DDemoPlugin.Shaders;
using NoireLib.Draw3D.Core;
using System;
using System.IO;
using System.Linq;

if (args.Length is not (1 or 2))
{
    Console.Error.WriteLine("Usage: Draw3DShaderBake <Shaders directory> [Debug bundle output]");
    return 2;
}

var flags = ShaderCompiler.Flags;
if (flags != 294913)
{
    Console.Error.WriteLine("The Draw3D Demo bake requires a Debug tool build.");
    return 2;
}

var expected = new[]
{
    "Lit|-|I|O|-", "Unlit|-|I|-|-", "Unlit|T|I|-|-", "Lit|-|I|O|G",
    "GroundDecal|-|-|-|-", "Unlit|-|-|-|-", "GroundDecal_Replay",
    "GroundDecal_Replay_T", "GroundDecal|-|-|-|G", "GroundDecal|T|-|-|G",
};
Check(DemoShaderPack.Variants.Select(x => x.Key).SequenceEqual(expected), "Wrong exact observed variant list");
var root = args[0];
var sources = Directory.EnumerateFiles(root, "*.hlsl*").ToDictionary(
    x => Path.GetFileName(x), File.ReadAllText, StringComparer.OrdinalIgnoreCase);
if (args.Length == 2)
{
    BakeProof.VerifyAndWrite(sources, args[1]);
    return 0;
}
var compiler = Enumerable.Repeat((byte)19, 32).ToArray();
var blob = new byte[32];
"DXBC"u8.CopyTo(blob);
blob[24] = 32;
var records = DemoShaderPack.Variants.Select(x =>
    new DemoBakedEntry(x.Key, DemoShaderPack.Fingerprint(x, DemoShaderPack.ExpandTwice(x, sources), flags), blob, blob)).ToArray();
using var output = new MemoryStream();
DemoShaderPack.Write(output, compiler, records);
var bytes = output.ToArray();
var valid = DemoShaderPack.Validate(bytes, compiler, sources, flags);
Check(valid != null, "Exact bundle rejected");
var damaged = bytes.ToArray();
damaged[45 + 41 + 16] ^= 1;
Check(DemoShaderPack.Validate(damaged, compiler, sources, flags) == null, "Unsealed shader bytes were accepted");
foreach (var variant in DemoShaderPack.Variants)
{
    var source = DemoShaderPack.ExpandTwice(variant, sources);
    Check(valid!.TryGet(variant.Key, source, variant.Defines, variant.Instanced, true, false, out var pair)
        && pair.Vertex.Length == 32 && pair.Pixel.Length == 32, $"Exact variant rejected: {variant.Key}");
    Check(!valid.TryGet(variant.Key, source, variant.Defines, !variant.Instanced, true, false, out _), "Wrong input layout accepted");
    Check(!valid.TryGet(variant.Key, source, variant.Defines, variant.Instanced, false, false, out _), "Missing input layout accepted");
    Check(!valid.TryGet(variant.Key, source, variant.Defines, variant.Instanced, true, true, out _), "Position-only layout accepted");
    Check(!valid.TryGet("custom:" + variant.Key, source, variant.Defines, variant.Instanced, true, false, out _), "Custom input accepted");
    Check(!valid.TryGet(variant.Key, source + "\n", variant.Defines, variant.Instanced, true, false, out _), "Changed source accepted");
    Check(!valid.TryGet(variant.Key, source, [("UNRELATED", "1")], variant.Instanced, true, false, out _), "Changed macros accepted");
}
var multiMacro = DemoShaderPack.Variants.First(x => x.Defines.Count > 1);
Check(!valid!.TryGet(multiMacro.Key, DemoShaderPack.ExpandTwice(multiMacro, sources), multiMacro.Defines.Reverse().ToArray(),
    multiMacro.Instanced, true, false, out _), "Macro order accepted");
var mismatched = new byte[32];
Check(DemoShaderPack.Validate(bytes, mismatched, sources, flags) == null, "Wrong compiler accepted");
Check(DemoShaderPack.Validate(bytes, compiler, sources, flags ^ 1) == null, "Wrong Debug flags accepted");
var originalInclude = sources["Common.hlsli"];
sources["Common.hlsli"] += "\n";
Check(DemoShaderPack.Validate(bytes, compiler, sources, flags) == null, "Changed transitive include accepted");
sources["Common.hlsli"] = originalInclude;
Check(DemoShaderPack.Validate(bytes.AsSpan(0, bytes.Length - 1), compiler, sources, flags) == null, "Truncated bundle accepted");
var duplicate = records.ToArray();
duplicate[^1] = duplicate[0];
using var bad = new MemoryStream();
DemoShaderPack.Write(bad, compiler, duplicate);
Check(DemoShaderPack.Validate(bad.ToArray(), compiler, sources, flags) == null, "Duplicate entry accepted");
var gate = new DemoShaderPackGate();
var old = gate.Begin() ?? throw new Exception("Initial validation not started");
Check(gate.Ready == null && !gate.Completed && gate.Begin() == null, "Duplicate or pending validation produced a pack");
gate.End();
var next = gate.Begin() ?? throw new Exception("Next validation not started");
Check(!gate.Complete(old, valid) && gate.Ready == null, "Unloaded generation published a pack");
Check(gate.Complete(next, null) && gate.Completed && gate.Ready == null, "Invalid pack did not terminate attempt");
Check(!gate.Complete(next, valid) && gate.Begin() == null, "Invalid pack was retried");
gate.End();
var validGeneration = gate.Begin() ?? throw new Exception("Ready validation not started");
Check(gate.Complete(validGeneration, valid) && ReferenceEquals(gate.Ready, valid), "Verified data was not published");
gate.End();
Check(gate.Ready == null, "Unloaded pack survived");
Console.WriteLine("Passed exact 10 variant identities and safe fallback checks.");
return 0;

static void Check(bool yes, string message)
{
    if (!yes)
        throw new InvalidOperationException(message);
}
