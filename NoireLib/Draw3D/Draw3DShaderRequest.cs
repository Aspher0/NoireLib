using NoireLib.Draw3D.Core;
using System.Collections.Generic;

namespace NoireLib.Draw3D;

/// <summary>Identifies a pipeline requested by the running renderer.</summary>
public readonly struct Draw3DShaderRequest
{
    internal Draw3DShaderRequest(string name, string source, IReadOnlyList<(string, string)>? defines, bool instanced, bool createLayout, bool positionOnly)
    {
        Name = name;
        Source = source;
        Defines = defines;
        Instanced = instanced;
        CreateLayout = createLayout;
        PositionOnly = positionOnly;
    }

    /// <summary>The pipeline key.</summary>
    public string Name { get; }

    /// <summary>The expanded HLSL source.</summary>
    public string Source { get; }

    /// <summary>The ordered compiler macros.</summary>
    public IReadOnlyList<(string Name, string Value)>? Defines { get; }

    /// <summary>Whether the input layout includes an instance stream.</summary>
    public bool Instanced { get; }

    /// <summary>Whether the pipeline requires an input layout.</summary>
    public bool CreateLayout { get; }

    /// <summary>Whether the input layout reads positions only.</summary>
    public bool PositionOnly { get; }

    /// <summary>The runtime compiler flags.</summary>
    public uint CompilerFlags => ShaderCompiler.Flags;

    /// <summary>The vertex shader entry point and target profile.</summary>
    public (string Entry, string Profile) VertexTarget => (ShaderCompiler.VertexEntry, ShaderCompiler.VertexProfile);

    /// <summary>The pixel shader entry point and target profile.</summary>
    public (string Entry, string Profile) PixelTarget => (ShaderCompiler.PixelEntry, ShaderCompiler.PixelProfile);
}
