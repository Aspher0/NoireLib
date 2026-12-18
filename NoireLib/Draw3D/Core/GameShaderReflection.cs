using System;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DirectX;
using static TerraFX.Interop.Windows.Windows;

namespace NoireLib.Draw3D.Core;

internal static unsafe class GameShaderReflection
{
    internal static ReadOnlySpan<byte> CameraParameter => "g_CameraParameter\0"u8;

    internal static ID3D11ShaderReflection* Open(ReadOnlySpan<byte> bytecode)
    {
        if (bytecode.IsEmpty)
            return null;

        ID3D11ShaderReflection* reflection = null;
        fixed (byte* blob = bytecode)
            return D3DReflect(blob, (nuint)bytecode.Length, __uuidof<ID3D11ShaderReflection>(), (void**)&reflection) >= 0 ? reflection : null;
    }

    internal static bool TryGetCameraSlot(ID3D11ShaderReflection* reflection, out uint slot, out bool hasBinding)
    {
        slot = 0;
        fixed (byte* name = CameraParameter)
        {
            D3D11_SHADER_INPUT_BIND_DESC description;
            hasBinding = reflection->GetResourceBindingDescByName((sbyte*)name, &description) >= 0;
            if (!hasBinding || description.Type != D3D_SHADER_INPUT_TYPE.D3D_SIT_CBUFFER
                || description.BindCount != 1 || description.BindPoint >= D3D11.D3D11_COMMONSHADER_CONSTANT_BUFFER_API_SLOT_COUNT)
                return false;

            slot = description.BindPoint;
            return true;
        }
    }
}
