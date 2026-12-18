using TerraFX.Interop.DirectX;

namespace NoireLib.Draw3D.Core;

// The private deferred list's shader objects, with no class instances.
internal unsafe struct ReplayProgramBindings
{
    private bool known;
    private ID3D11VertexShader* vertex;
    private ID3D11PixelShader* pixel;

    internal void Invalidate() => known = false;

    internal void Bind(ID3D11DeviceContext* context, ID3D11VertexShader* vs, ID3D11PixelShader* ps)
    {
        if (!known || vertex != vs)
        {
            context->VSSetShader(vs, null, 0);
            vertex = vs;
        }

        if (!known || pixel != ps)
        {
            context->PSSetShader(ps, null, 0);
            pixel = ps;
        }

        known = true;
    }
}
