#if NOIRE_DRAW3D_DEMO_SHADER_PACK
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NoireDraw3DDemoPlugin.Shaders;

internal static unsafe partial class CompilerFingerprint
{
    // Do not load a compiler just to inspect the optional pack.
    public static byte[]? LoadedCompilerFingerprint()
    {
        try
        {
            var module = GetModuleHandle("d3dcompiler_47.dll");
            if (module == 0)
                return null;

            var path = stackalloc char[1024];
            var length = GetModuleFileName(module, path, 1024);
            if (length is 0 or >= 1024)
                return null;

            using var file = File.OpenRead(new string(path, 0, (int)length));
            return file.Length is > 0 and <= 16_777_216 ? SHA256.HashData(file) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandle(string name);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleFileNameW")]
    private static partial uint GetModuleFileName(nint module, char* fileName, uint size);
}
#endif
