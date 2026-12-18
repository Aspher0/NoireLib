using NoireLib.Draw3D.Core;
using System;

namespace NoireLib.Draw3D;

public static unsafe partial class NoireDraw3D
{
    /// <summary>Registers a bytecode provider used before compiling uncached pipelines.</summary>
    /// <param name="provider">The thread-safe lookup for trusted bytecode matching this renderer and compiler.</param>
    /// <returns>The registration to dispose when the provider is no longer needed.</returns>
    /// <exception cref="InvalidOperationException">Another provider is already registered.</exception>
    public static IDisposable RegisterShaderBytecodeProvider(Draw3DShaderBytecodeProvider provider)
        => ShaderBytecodeRegistration.Register(provider);
}
