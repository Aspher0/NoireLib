using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace NoireLib.Draw3D.Core;

internal static partial class ShaderCompiler
{
    private const uint D3DCompileDebug = 1u << 0;              // D3DCOMPILE_DEBUG
    private const uint D3DCompileOptimizationLevel3 = 1u << 15; // D3DCOMPILE_OPTIMIZATION_LEVEL3
    private const uint D3DCompileWarningsAreErrors = 1u << 18;  // D3DCOMPILE_WARNINGS_ARE_ERRORS
    public const uint Flags = D3DCompileOptimizationLevel3 | D3DCompileWarningsAreErrors
#if DEBUG
        | D3DCompileDebug
#endif
        ;

    internal const string VertexEntry = "vs";
    internal const string VertexProfile = "vs_5_0";
    internal const string PixelEntry = "ps";
    internal const string PixelProfile = "ps_5_0";

    public static string ExpandIncludes(string source, IReadOnlyDictionary<string, string> files, int depth = 0)
    {
        if (depth > 8)
            throw new InvalidOperationException("Draw3D: shader include depth exceeded (cycle?).");

        return Regex.Replace(source, "^\\s*#include\\s+\"([^\"]+)\"\\s*$", match =>
        {
            var key = match.Groups[1].Value;
            return files.TryGetValue(key, out var included)
                ? ExpandIncludes(included, files, depth + 1)
                : throw new InvalidOperationException($"Draw3D: shader include '{key}' not found.");
        }, RegexOptions.Multiline);
    }
}
