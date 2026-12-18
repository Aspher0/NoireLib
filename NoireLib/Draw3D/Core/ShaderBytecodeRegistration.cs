using System;
using System.Collections.Generic;
using System.Threading;

namespace NoireLib.Draw3D.Core;

internal sealed class ShaderBytecodeRegistration : IDisposable
{
    private static ShaderBytecodeRegistration? active;
    private readonly Draw3DShaderBytecodeProvider provider;

    private ShaderBytecodeRegistration(Draw3DShaderBytecodeProvider provider) => this.provider = provider;

    internal static IDisposable Register(Draw3DShaderBytecodeProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var lease = new ShaderBytecodeRegistration(provider);
        return Interlocked.CompareExchange(ref active, lease, null) == null
            ? lease : throw new InvalidOperationException("A Draw3D shader bytecode provider is already registered.");
    }

    internal static (ReadOnlyMemory<byte> Vertex, ReadOnlyMemory<byte> Pixel)? Resolve(
        string name, string source, IReadOnlyList<(string, string)>? defines, bool instanced, bool createLayout, bool positionOnly)
    {
        try
        {
            var lease = Volatile.Read(ref active);
            if (lease == null)
                return null;

            var request = new Draw3DShaderRequest(name, source, defines, instanced, createLayout, positionOnly);
            if (lease.provider(in request) is { } pair
                && !pair.Vertex.IsEmpty && !pair.Pixel.IsEmpty && ReferenceEquals(Volatile.Read(ref active), lease))
                return pair;
        }
        catch (Exception ex)
        {
            NoireLogger.LogWarning<ShaderBytecodeRegistration>($"Shader bytecode provider rejected '{name}': {ex.Message}", "[Draw3D] ");
        }

        return null;
    }

    public void Dispose() => Interlocked.CompareExchange(ref active, null, this);
}
