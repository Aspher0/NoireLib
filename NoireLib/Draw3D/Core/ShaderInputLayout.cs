using System;
using TerraFX.Interop.DirectX;

namespace NoireLib.Draw3D.Core;

internal static unsafe class ShaderInputLayout
{
    public static bool TryCreate(ID3D11Device* device, void* bytecode, nuint byteCount, bool instanced, bool positionOnly, ID3D11InputLayout** layout)
    {
        ReadOnlySpan<byte> position = "POSITION\0"u8;
        ReadOnlySpan<byte> normal = "NORMAL\0"u8;
        ReadOnlySpan<byte> texcoord = "TEXCOORD\0"u8;
        ReadOnlySpan<byte> color = "COLOR\0"u8;
        ReadOnlySpan<byte> tangent = "TANGENT\0"u8;
        ReadOnlySpan<byte> iworld = "IWORLD\0"u8;
        ReadOnlySpan<byte> icolor = "ICOLOR\0"u8;

        fixed (byte* pPosition = position)
        fixed (byte* pNormal = normal)
        fixed (byte* pTexcoord = texcoord)
        fixed (byte* pColor = color)
        fixed (byte* pTangent = tangent)
        fixed (byte* pIWorld = iworld)
        fixed (byte* pIColor = icolor)
        {
            // D3D11 permits unconsumed semantics.
            var elements = stackalloc D3D11_INPUT_ELEMENT_DESC[10];
            var count = 0u;
            elements[count++] = Element(pPosition, 0, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, 0, 0);
            if (positionOnly)
                return device->CreateInputLayout(elements, count, bytecode, byteCount, layout) >= 0;

            elements[count++] = Element(pNormal, 0, DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT, 0, 12);
            elements[count++] = Element(pTexcoord, 0, DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT, 0, 24);
            elements[count++] = Element(pColor, 0, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 0, 32);
            elements[count++] = Element(pTangent, 0, DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT, 0, 48);

            if (instanced)
            {
                for (uint i = 0; i < 4; i++)
                    elements[count++] = InstanceElement(pIWorld, i, i * 16);
                elements[count++] = InstanceElement(pIColor, 0, 64);
            }

            return device->CreateInputLayout(elements, count, bytecode, byteCount, layout) >= 0;
        }
    }

    private static D3D11_INPUT_ELEMENT_DESC Element(byte* semantic, uint index, DXGI_FORMAT format, uint slot, uint offset) => new()
    {
        SemanticName = (sbyte*)semantic,
        SemanticIndex = index,
        Format = format,
        InputSlot = slot,
        AlignedByteOffset = offset,
        InputSlotClass = D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_VERTEX_DATA,
    };

    private static D3D11_INPUT_ELEMENT_DESC InstanceElement(byte* semantic, uint index, uint offset) => new()
    {
        SemanticName = (sbyte*)semantic,
        SemanticIndex = index,
        Format = DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
        InputSlot = 1,
        AlignedByteOffset = offset,
        InputSlotClass = D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_INSTANCE_DATA,
        InstanceDataStepRate = 1,
    };
}
