using System;
using TerraFX.Interop.DirectX;

namespace NoireLib.Draw3D.Core;

internal readonly unsafe record struct ShadowCameraLayout(uint Slot, int ViewOffset, int ClipOffset)
{
    internal static ShadowCameraLayout? Read(ReadOnlySpan<byte> bytecode, out bool hasCameraBinding)
    {
        hasCameraBinding = false;
        var reflection = GameShaderReflection.Open(bytecode);
        if (reflection == null)
            return null;

        try
        {
            fixed (byte* name = GameShaderReflection.CameraParameter)
            {
                if (!GameShaderReflection.TryGetCameraSlot(reflection, out var slot, out hasCameraBinding))
                    return null;

                var buffer = reflection->GetConstantBufferByName((sbyte*)name);
                D3D11_SHADER_BUFFER_DESC description;
                if (buffer == null || buffer->GetDesc(&description) < 0 || description.Type != D3D_CBUFFER_TYPE.D3D_CT_CBUFFER)
                    return null;

                if (!TryReadCameraRows(buffer, (sbyte*)name, description.Size, out var viewOffset, out var clipOffset)
                    || (viewOffset + ShadowInject.ViewSize > clipOffset && clipOffset + ShadowInject.ClipSize > viewOffset))
                    return null;

                return new ShadowCameraLayout(slot, viewOffset, clipOffset);
            }
        }
        finally
        {
            reflection->Release();
        }
    }

    private static bool TryReadCameraRows(ID3D11ShaderReflectionConstantBuffer* buffer, sbyte* name, uint size,
        out int viewOffset, out int clipOffset)
    {
        viewOffset = 0;
        clipOffset = 0;
        var variable = buffer->GetVariableByName(name);
        D3D11_SHADER_VARIABLE_DESC parent;
        if (variable == null || variable->GetDesc(&parent) < 0)
        {
            return TryReadRows(buffer, "m_ViewMatrix\0"u8, 3, size, out viewOffset)
                && TryReadRows(buffer, "m_ProjectionMatrix\0"u8, 4, size, out clipOffset);
        }

        var type = variable->GetType();
        D3D11_SHADER_TYPE_DESC description;
        return InRange(parent.StartOffset, parent.Size, Math.Min(size, int.MaxValue))
            && type != null && type->GetDesc(&description) >= 0
            && description.Class == D3D_SHADER_VARIABLE_CLASS.D3D_SVC_STRUCT && description.Elements == 0
            && TryReadMemberRows(type, "m_ViewMatrix\0"u8, 3, in parent, out viewOffset)
            && TryReadMemberRows(type, "m_ProjectionMatrix\0"u8, 4, in parent, out clipOffset);
    }

    private static bool TryReadMemberRows(ID3D11ShaderReflectionType* type, ReadOnlySpan<byte> name, uint rows,
        in D3D11_SHADER_VARIABLE_DESC parent, out int offset)
    {
        offset = 0;
        fixed (byte* member = name)
        {
            // Struct member offsets are relative to the parent variable.
            if (!TryGetRowType(type->GetMemberTypeByName((sbyte*)member), rows, out var memberOffset)
                || !InRange(memberOffset, rows * 16, parent.Size))
                return false;

            offset = (int)(parent.StartOffset + memberOffset);
            return offset % 16 == 0;
        }
    }

    private static bool TryReadRows(ID3D11ShaderReflectionConstantBuffer* buffer, ReadOnlySpan<byte> name, uint rows, uint size, out int offset)
    {
        offset = 0;
        fixed (byte* member = name)
        {
            var variable = buffer->GetVariableByName((sbyte*)member);
            D3D11_SHADER_VARIABLE_DESC description;
            if (variable == null || variable->GetDesc(&description) < 0 || description.Size != rows * 16
                || description.StartOffset % 16 != 0 || !InRange(description.StartOffset, description.Size, Math.Min(size, int.MaxValue))
                || !TryGetRowType(variable->GetType(), rows, out _))
                return false;

            offset = (int)description.StartOffset;
            return true;
        }
    }

    private static bool TryGetRowType(ID3D11ShaderReflectionType* type, uint rows, out uint offset)
    {
        offset = 0;
        D3D11_SHADER_TYPE_DESC description;
        if (type == null || type->GetDesc(&description) < 0
            || description.Class != D3D_SHADER_VARIABLE_CLASS.D3D_SVC_MATRIX_ROWS
            || description.Type != D3D_SHADER_VARIABLE_TYPE.D3D_SVT_FLOAT
            || description.Rows != rows || description.Columns != 4 || description.Elements != 0)
            return false;

        offset = description.Offset;
        return true;
    }

    private static bool InRange(uint offset, uint count, uint size)
        => offset <= size && count <= size - offset;

    internal bool Fits(uint byteWidth)
        => byteWidth >= ViewOffset + ShadowInject.ViewSize && byteWidth >= ClipOffset + ShadowInject.ClipSize;

    internal static bool IsLegacyDirect(uint byteWidth) => byteWidth == ShadowInject.DirectVpSize;

    internal static bool WritesDepth(bool writableView, bool enabled, bool writeMask) => writableView && enabled && writeMask;

    internal static bool WritesDepth(ID3D11DeviceContext* context)
    {
        ID3D11DepthStencilView* view = null;
        context->OMGetRenderTargets(0, null, &view);
        if (view == null)
            return false;

        var viewDescription = default(D3D11_DEPTH_STENCIL_VIEW_DESC);
        view->GetDesc(&viewDescription);
        view->Release();

        var writableView = (viewDescription.Flags & (uint)D3D11_DSV_FLAG.D3D11_DSV_READ_ONLY_DEPTH) == 0;
        if (!writableView)
            return false;

        ID3D11DepthStencilState* state = null;
        context->OMGetDepthStencilState(&state, null);
        if (state == null)
            return true;

        var description = default(D3D11_DEPTH_STENCIL_DESC);
        state->GetDesc(&description);
        state->Release();

        return WritesDepth(writableView, description.DepthEnable != 0,
            description.DepthWriteMask == D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL);
    }
}
