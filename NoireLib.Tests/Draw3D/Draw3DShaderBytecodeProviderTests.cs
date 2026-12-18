using FluentAssertions;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Core;
using System;
using Xunit;

namespace NoireLib.Tests.Draw3D;

/// <summary>Verifies optional shader bytecode registration and fallback.</summary>
public class Draw3DShaderBytecodeProviderTests
{
    [Fact]
    public void Resolve_DisposedOldRegistration_KeepsNewRegistration()
    {
        static (ReadOnlyMemory<byte>, ReadOnlyMemory<byte>)? Lookup(in Draw3DShaderRequest request)
            => request.Name == "fixture" && request.Source == "hlsl" && request.Instanced && request.CreateLayout
                && !request.PositionOnly && request.Defines is [("TEST", "1")]
                && request.CompilerFlags == ShaderCompiler.Flags && request.VertexTarget == ("vs", "vs_5_0")
                && request.PixelTarget == ("ps", "ps_5_0")
                ? (new byte[] { 1 }, new byte[] { 2 }) : null;

        var old = NoireDraw3D.RegisterShaderBytecodeProvider(Lookup);
        try
        {
            Action duplicate = () => NoireDraw3D.RegisterShaderBytecodeProvider(Lookup);
            duplicate.Should().Throw<InvalidOperationException>();
        }
        finally
        {
            old.Dispose();
        }

        using (NoireDraw3D.RegisterShaderBytecodeProvider(Lookup))
        {
            old.Dispose();
            var hit = ShaderBytecodeRegistration.Resolve("fixture", "hlsl", [("TEST", "1")], true, true, false);
            hit.HasValue.Should().BeTrue();
            hit!.Value.Pixel.Span[0].Should().Be(2);
            ShaderBytecodeRegistration.Resolve("fixture", "changed", null, true, true, false).HasValue.Should().BeFalse();
        }

        ShaderBytecodeRegistration.Resolve("fixture", "hlsl", null, true, true, false).HasValue.Should().BeFalse();
    }

    [Fact]
    public void Resolve_ThrowingOrEmptyProvider_FallsBack()
    {
        using (NoireDraw3D.RegisterShaderBytecodeProvider(static (in Draw3DShaderRequest _) => throw new InvalidOperationException()))
            ShaderBytecodeRegistration.Resolve("", "", null, false, false, false).HasValue.Should().BeFalse();

        using (NoireDraw3D.RegisterShaderBytecodeProvider(static (in Draw3DShaderRequest _) => (new byte[] { 1 }, default)))
            ShaderBytecodeRegistration.Resolve("", "", null, false, false, false).HasValue.Should().BeFalse();
    }
}
