using RenderManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Manager;
using System;
using System.Collections.Generic;

namespace NoireLib.Draw3D.Core;

// The game's character shaders, for Draw3D lights' shadows: which draws of its G-buffer pass are characters, told by
// the package their pixel shader comes from, and the constant-buffer slot each vertex shader reads g_CameraParameter
// from, read in its own bytecode. The world is drawn from the scene graph instead (GameShadowWorld). Rebuilt when a
// package is loaded or reloaded.
internal sealed unsafe class GameCharacterShaders
{
    private HashSet<nint> pixelShaders = new();
    private Dictionary<nint, int> cameraSlots = new();
    private nint[] identities = Array.Empty<nint>();

    public int Count => cameraSlots.Count;

    public bool TryGetCameraSlot(nint pixelShader, nint vertexShader, out int cameraSlot)
    {
        cameraSlot = -1;
        return pixelShaders.Contains(pixelShader) && cameraSlots.TryGetValue(vertexShader, out cameraSlot);
    }

    // By package file: characters' bodies, clothes, hair and eyes. Their occlusion proxies and glass cast nothing.
    internal static bool IsCharacterPackage(string file)
    {
        var name = file.EndsWith(".shpk", StringComparison.OrdinalIgnoreCase) ? file[..^5] : file;
        name = name.ToLowerInvariant();
        if (name is "skin" or "hair" or "iris")
            return true;

        return name.StartsWith("character", StringComparison.Ordinal) && !name.Contains("occlusion") && !name.Contains("glass");
    }

    // Render thread. Cheap when nothing changed: one pointer per package.
    public void Refresh()
    {
        var manager = RenderManager.Instance();
        if (manager == null)
            return;

        var handles = manager->ShaderManager.ShaderPackageResourceHandles;
        var changed = identities.Length != handles.Length;
        if (changed)
            identities = new nint[handles.Length];

        for (var i = 0; i < handles.Length; i++)
        {
            var handle = handles[i].Value;
            var identity = handle != null ? (nint)handle->ShaderPackage : 0;
            if (identities[i] != identity)
            {
                identities[i] = identity;
                changed = true;
            }
        }

        if (!changed)
            return;

        var pixels = new HashSet<nint>();
        var slots = new Dictionary<nint, int>();
        for (var i = 0; i < handles.Length; i++)
        {
            var handle = handles[i].Value;
            if (handle == null || handle->ShaderPackage == null)
                continue;

            var file = handle->FileName.ToString();
            var slash = file.LastIndexOf('/');
            if (!IsCharacterPackage(slash >= 0 ? file[(slash + 1)..] : file))
                continue;

            ref var pixelShaders = ref handle->ShaderPackage->PixelShaders.Vector;
            for (var p = 0L; p < pixelShaders.LongCount; p++)
            {
                var shader = pixelShaders[p].Value;
                if (shader != null && shader->DirectXObject != null)
                    pixels.Add((nint)shader->DirectXObject);
            }

            ref var vertexShaders = ref handle->ShaderPackage->VertexShaders.Vector;
            for (var v = 0L; v < vertexShaders.LongCount; v++)
            {
                var shader = vertexShaders[v].Value;
                if (shader == null || shader->DirectXObject == null || shader->DxbcBlob == null)
                    continue;

                var slot = CameraSlot(shader->DxbcBlob, shader->PVShader.DxbcBlobSize);
                if (slot >= 0)
                    slots[(nint)shader->DirectXObject] = slot;
            }
        }

        pixelShaders = pixels;
        cameraSlots = slots;
    }

    private static int CameraSlot(byte* blob, uint size)
    {
        var reflection = size <= int.MaxValue
            ? GameShaderReflection.Open(new ReadOnlySpan<byte>(blob, (int)size))
            : null;
        if (reflection == null)
            return -1;

        try
        {
            return GameShaderReflection.TryGetCameraSlot(reflection, out var slot, out _) ? (int)slot : -1;
        }
        finally
        {
            reflection->Release();
        }
    }

    public void Reset()
    {
        pixelShaders = new HashSet<nint>();
        cameraSlots = new Dictionary<nint, int>();
        identities = Array.Empty<nint>();
    }
}
