using NoireLib.Helpers;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace NoireLib.Draw3D.Core;

internal static class ShaderSourceFiles
{
    internal static Dictionary<string, string> LoadEmbeddedSources(Assembly assembly)
    {
        const string Folder = ".Draw3D.Shaders.";
        var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var resource in FileHelper.FindEmbeddedResources(assembly, Folder))
        {
            var source = FileHelper.ReadEmbeddedText(assembly, resource);
            if (source == null)
                continue;

            var fileName = resource[(resource.IndexOf(Folder, StringComparison.OrdinalIgnoreCase) + Folder.Length)..];
            sources[fileName] = source;
        }

        return sources;
    }
}
