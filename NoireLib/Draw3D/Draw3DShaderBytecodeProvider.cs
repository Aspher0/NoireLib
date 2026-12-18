using System;

namespace NoireLib.Draw3D;

/// <summary>Returns trusted, matching vertex and pixel bytecode, or null to compile the shader normally.</summary>
/// <param name="request">The renderer's compiler inputs and requested layout.</param>
/// <returns>The read-only shader bytes, or null.</returns>
public delegate (ReadOnlyMemory<byte> Vertex, ReadOnlyMemory<byte> Pixel)? Draw3DShaderBytecodeProvider(in Draw3DShaderRequest request);
