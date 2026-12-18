#if NOIRE_DRAW3D_DEMO_SHADER_PACK
using NoireLib.Draw3D;
using NoireLib.Draw3D.Core;
using NoireLib.Enums;
using System;
using NoireLib.Helpers;
using System.Threading;

namespace NoireDraw3DDemoPlugin.Shaders;

internal sealed class DemoShaderPackRuntime : IDisposable
{
    private readonly DemoShaderPackGate gate = new();
    private readonly IDisposable registration;

    private DemoShaderPackRuntime()
    {
        registration = NoireDraw3D.RegisterShaderBytecodeProvider(Resolve);
    }

    public static DemoShaderPackRuntime? TryStart()
    {
        var runtime = SafeExecutor.ExecuteSafely(static () => new DemoShaderPackRuntime(), defaultValue: null, behavior: ExceptionBehavior.Suppress);
        if (runtime == null)
            return null;

        var gate = runtime.gate;
        var generation = gate.Begin()!;
        try
        {
            if (ThreadPool.QueueUserWorkItem(static state =>
            {
                var (gate, generation) = state;
                if (gate.IsCurrent(generation))
                    gate.Complete(generation, SafeExecutor.ExecuteSafely(Validate, defaultValue: null, behavior: ExceptionBehavior.Suppress));
            }, (gate, generation), preferLocal: false))
                return runtime;
        }
        catch (Exception)
        {
            runtime.Dispose();
            return null;
        }

        runtime.Dispose();
        return null;
    }

    private (ReadOnlyMemory<byte> Vertex, ReadOnlyMemory<byte> Pixel)? Resolve(in Draw3DShaderRequest request)
        => request.CompilerFlags == ShaderCompiler.Flags
            && request.VertexTarget == (ShaderCompiler.VertexEntry, ShaderCompiler.VertexProfile)
            && request.PixelTarget == (ShaderCompiler.PixelEntry, ShaderCompiler.PixelProfile)
            && gate.Ready?.TryGet(request.Name, request.Source, request.Defines, request.Instanced, request.CreateLayout, request.PositionOnly, out var pair) == true
            ? (pair.Vertex, pair.Pixel) : null;

    public void Dispose()
    {
        registration.Dispose();
        gate.End();
    }

    private static DemoShaderPack? Validate()
    {
        if (CompilerFingerprint.LoadedCompilerFingerprint() is not { } compiler)
            return null;

        var assembly = typeof(DemoShaderPackRuntime).Assembly;
        using var stream = assembly.GetManifestResourceStream(DemoShaderPack.Resource);
        if (stream == null || stream.Length is <= 0 or > DemoShaderPack.MaximumSize)
            return null;

        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return DemoShaderPack.Validate(bytes, compiler, ShaderSourceFiles.LoadEmbeddedSources(typeof(NoireDraw3D).Assembly), ShaderCompiler.Flags);
    }
}
#endif
