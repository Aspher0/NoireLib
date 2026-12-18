using System.Numerics;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// What a Draw3D light needs of the game's light shader, learnt from a game frame: a recorded pointlighting shading draw
// (two targets, blend ONE/ONE) whose inputs hold no shadow map. Its pixel shader, its samplers and blend, and what each
// of its input slots is: the depth, the occlusion, the shader-type buffer, a G-buffer target, or a table that never
// changes (the attenuation curve). Two are kept: one for an unshadowed light, and one whose light is multiplied by a
// screen shadow mask (g_SamplerShadow, R8: 1 lit, 0 shadowed), as the game shades its shadowed lamps. For each, the
// variant reading the most inputs wins: the game also draws diffuse-only lights.
//
// The game renders that mask with another pointlighting variant, one R8 target, from the light's shadow maps
// (g_SamplerOmniShadowStatic and Dynamic, compared in a sampler of its own) and its index table, a cube naming the map
// face of each direction. That draw is kept too, with the layout of the game's maps (OmniShadowLayout) and its
// g_ShadowBiasParameter, read back once. Kept for the session; the game's package holds the shaders for as long.
internal sealed unsafe partial class GameDrawCapture
{
    internal enum LightInput : byte
    {
        None,
        Depth,
        Occlusion,
        TypeBuffer,
        GBuffer,
        Static,
        ShadowMask,
        OmniShadow,
        IndexTable,
    }

    internal sealed class LightTemplate
    {
        public ID3D11PixelShader* Ps;
        public ID3D11BlendState* Blend;
        public ushort Variant;
        public int InputCount;
        public readonly LightInput[] Inputs = new LightInput[MaxResources];

        // The G-buffer target a GBuffer slot reads.
        public readonly int[] GBufferIndex = new int[MaxResources];

        // The game's own view of a Static or IndexTable slot's texture, kept alive.
        public readonly nint[] StaticSrvs = new nint[MaxResources];
        public readonly nint[] Samplers = new nint[MaxResources];

        // Slot and role of each input, for the report.
        public string DescribeInputs()
        {
            var text = new System.Text.StringBuilder();
            for (var slot = 0; slot < MaxResources; slot++)
            {
                if (Inputs[slot] != LightInput.None)
                    text.Append(text.Length == 0 ? string.Empty : " ").Append($"t{slot} {Inputs[slot]}");
            }

            return text.ToString();
        }

        public void Release()
        {
            ComPtrUtil.Release(ref Ps);
            ComPtrUtil.Release(ref Blend);
            for (var i = 0; i < MaxResources; i++)
            {
                ReleaseUnknown(ref StaticSrvs[i]);
                ReleaseUnknown(ref Samplers[i]);
            }
        }
    }

    public LightTemplate? PointLightTemplate { get; private set; }

    // The same with a ShadowMask slot.
    public LightTemplate? MaskedPointLightTemplate { get; private set; }

    // The draw of a shadowed lamp's mask, and the layout of the maps it reads.
    public LightTemplate? ShadowMaskTemplate { get; private set; }

    public OmniShadowLayout? OmniLayout { get; private set; }

    // g_ShadowBiasParameter as the game's mask draw read it: character bias, world bias, angle threshold.
    public Vector4 ShadowBias { get; private set; }

    // The share of the game's index table its own lamp's face matrices agree with, read as the shader reads it; near 1
    // when Draw3D's maps follow the game's layout.
    public float IndexTableAgreement { get; private set; }

    // Why the last mask draw met taught nothing, for the report.
    public string ShadowMaskFailure { get; private set; } = string.Empty;

    // A mask shader already tried: a failure is not read back again every frame.
    private nint triedMaskPs;

    // Set by OnDraw while the draw in flight is the frame's first lit composite.
    public bool IsLitCompositeDraw { get; private set; }

    private bool litCompositeSeen;

    // The full variants read nine inputs: depth, the shader-type buffer, G-buffer targets, the tables, and the occlusion
    // or the shadow mask.
    private const int FullLightInputs = 9;

    // The mask variant's g_ShadowBiasParameter and g_OmniShadowParam registers, and the latter's size in floats: two
    // maps (static, dynamic), each four face matrices, a resolution and four face rectangles.
    private const int LightParamSlot = 2;
    private const int ShadowBiasSlot = 4;
    private const int OmniShadowParamSlot = 5;
    internal const int OmniShadowParamFloats = 168;
    internal const int OmniShadowMapFloats = 84;
    internal const int OmniShadowRectangles = 68;

    private void LearnLightTemplate(ID3D11Device* device, ID3D11DeviceContext* ctx, Record record)
    {
        if (record.TargetCount == 1)
        {
            LearnShadowMaskTemplate(device, ctx, record);
            return;
        }

        if ((PointLightTemplate is { InputCount: >= FullLightInputs } && MaskedPointLightTemplate is { InputCount: >= FullLightInputs })
            || OcclusionResource == 0 || record.TargetCount != 2 || record.Blend == null || record.Ps == null)
            return;

        D3D11_BLEND_DESC blend;
        record.Blend->GetDesc(&blend);
        var target = blend.RenderTarget[0];
        if (target.BlendEnable == 0 || target.SrcBlend != D3D11_BLEND.D3D11_BLEND_ONE || target.DestBlend != D3D11_BLEND.D3D11_BLEND_ONE)
            return;

        var template = new LightTemplate { Variant = record.Variant };
        var hasDepth = false;
        var hasNormals = false;
        var masked = false;
        for (var slot = 0; slot < MaxResources; slot++)
        {
            var srv = (ID3D11ShaderResourceView*)record.PsSrvs[slot];
            if (srv == null)
                continue;

            var input = Classify(srv, out var gbufferIndex);
            if (input is LightInput.None or LightInput.OmniShadow or LightInput.IndexTable)
                return;

            template.Inputs[slot] = input;
            template.GBufferIndex[slot] = gbufferIndex;
            template.InputCount++;
            hasDepth |= input == LightInput.Depth;
            hasNormals |= input == LightInput.GBuffer && gbufferIndex == 0;
            masked |= input == LightInput.ShadowMask;
        }

        var current = masked ? MaskedPointLightTemplate : PointLightTemplate;
        if (!hasDepth || !hasNormals || (current != null && current.InputCount >= template.InputCount))
            return;

        Keep(template, record);
        current?.Release();
        if (masked)
            MaskedPointLightTemplate = template;
        else
            PointLightTemplate = template;
    }

    // The mask draw: one screen-sized R8 target, the depth, the G-buffer, at least one shadow map and the index table.
    private void LearnShadowMaskTemplate(ID3D11Device* device, ID3D11DeviceContext* ctx, Record record)
    {
        if (ShadowMaskTemplate != null || record.Ps == null || (nint)record.Ps == triedMaskPs || gbufferTargetCount == 0)
            return;

        var target = record.Targets[0];
        if (target.ViewFormat != DXGI_FORMAT.DXGI_FORMAT_R8_UNORM || target.Width != gbufferTargets[0].Width || target.Height != gbufferTargets[0].Height)
            return;

        var template = new LightTemplate { Variant = record.Variant };
        var hasDepth = false;
        ID3D11ShaderResourceView* map = null;
        ID3D11ShaderResourceView* table = null;
        for (var slot = 0; slot < MaxResources; slot++)
        {
            var srv = (ID3D11ShaderResourceView*)record.PsSrvs[slot];
            if (srv == null)
                continue;

            var input = Classify(srv, out var gbufferIndex);
            if (input is LightInput.None or LightInput.ShadowMask)
                return;

            template.Inputs[slot] = input;
            template.GBufferIndex[slot] = gbufferIndex;
            template.InputCount++;
            hasDepth |= input == LightInput.Depth;
            if (input == LightInput.OmniShadow)
                map = srv;
            else if (input == LightInput.IndexTable)
                table = srv;
        }

        if (!hasDepth || map == null || table == null)
            return;

        triedMaskPs = (nint)record.Ps;
        var layout = LearnOmniLayout(device, ctx, record, map, table, out var bias, out var agreement, out var failure);
        if (layout == null)
        {
            ShadowMaskFailure = failure;
            return;
        }

        Keep(template, record);
        ShadowMaskTemplate = template;
        OmniLayout = layout;
        ShadowBias = bias;
        IndexTableAgreement = agreement;
        ShadowMaskFailure = string.Empty;
    }

    // The comparison the game's map sampler makes, its face size and the faces its index table names, read back once.
    private OmniShadowLayout? LearnOmniLayout(ID3D11Device* device, ID3D11DeviceContext* ctx, Record record, ID3D11ShaderResourceView* map,
        ID3D11ShaderResourceView* table, out Vector4 bias, out float agreement, out string failure)
    {
        bias = default;
        agreement = 0f;
        var reversed = false;
        var comparison = false;
        for (var slot = 0; slot < MaxResources && !comparison; slot++)
        {
            if (record.PsSamplers[slot] == 0)
                continue;

            D3D11_SAMPLER_DESC desc;
            ((ID3D11SamplerState*)record.PsSamplers[slot])->GetDesc(&desc);
            if (((int)desc.Filter & ComparisonFilterBit) == 0)
                continue;

            comparison = true;
            reversed = desc.ComparisonFunc is D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER or D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER_EQUAL;
        }

        if (!comparison)
        {
            failure = "the mask draw binds no comparison sampler";
            return null;
        }

        float[]? omni;
        float[]? lightParam;
        float[]? colours;
        int width, height;
        copyingOurs = true;
        try
        {
            omni = GpuReadback.Floats(device, ctx, record.PsCbCopies[OmniShadowParamSlot], OmniShadowParamFloats);
            lightParam = GpuReadback.Floats(device, ctx, record.PsCbCopies[LightParamSlot], 64);
            if (GpuReadback.Floats(device, ctx, record.PsCbCopies[ShadowBiasSlot], 4) is { } read)
                bias = new Vector4(read[0], read[1], read[2], read[3]);
            colours = GpuReadback.CubeColours(device, ctx, table, out width, out height, out failure);
        }
        finally
        {
            copyingOurs = false;
        }

        if (omni == null)
        {
            failure = "g_OmniShadowParam could not be read";
            return null;
        }

        if (colours == null)
        {
            failure = $"the index table could not be read: {failure}";
            return null;
        }

        D3D11_TEXTURE2D_DESC mapDesc;
        ((ID3D11Texture2D*)ResourceOf(map))->GetDesc(&mapDesc);
        var faceSize = 0;
        for (var element = 0; element < 2; element++)
        {
            var at = (element * OmniShadowMapFloats) + OmniShadowRectangles;
            var rectangle = new Vector4(omni[at], omni[at + 1], omni[at + 2], omni[at + 3]);
            faceSize = System.Math.Max(faceSize, OmniShadowLayout.FaceSizeOf(rectangle, mapDesc.Width, mapDesc.Height));
        }

        if (faceSize == 0)
        {
            failure = "g_OmniShadowParam names no face";
            return null;
        }

        var faces = new byte[colours.Length / 4];
        for (var i = 0; i < faces.Length; i++)
            faces[i] = OmniShadowLayout.FaceOf(colours[(i * 4) + 1], colours[(i * 4) + 2], colours[(i * 4) + 3]);

        if (lightParam != null)
            agreement = OmniShadowLayout.AgreementWithLamp(faces, width, height, omni, lightParam);

        return OmniShadowLayout.FromIndexTable(faces, width, height, faceSize, reversed, out failure);
    }

    // D3D11_FILTER's comparison flag.
    private const int ComparisonFilterBit = 0x80;

    // The template's shader, blend, samplers and unchanging textures, kept alive.
    private static void Keep(LightTemplate template, Record record)
    {
        for (var slot = 0; slot < MaxResources; slot++)
        {
            if (template.Inputs[slot] is LightInput.Static or LightInput.IndexTable)
            {
                ((IUnknown*)record.PsSrvs[slot])->AddRef();
                template.StaticSrvs[slot] = record.PsSrvs[slot];
            }

            if (record.PsSamplers[slot] != 0)
            {
                ((IUnknown*)record.PsSamplers[slot])->AddRef();
                template.Samplers[slot] = record.PsSamplers[slot];
            }
        }

        record.Ps->AddRef();
        template.Ps = record.Ps;
        if (record.Blend != null)
        {
            record.Blend->AddRef();
            template.Blend = record.Blend;
        }
    }

    // None for an input a Draw3D light cannot supply: a screen texture it does not know.
    private LightInput Classify(ID3D11ShaderResourceView* srv, out int gbufferIndex)
    {
        gbufferIndex = -1;
        D3D11_SHADER_RESOURCE_VIEW_DESC view;
        srv->GetDesc(&view);
        if (view.ViewDimension == D3D_SRV_DIMENSION.D3D11_SRV_DIMENSION_TEXTURECUBE)
            return LightInput.IndexTable;

        var resource = ResourceOf(srv);
        if (resource == 0)
            return LightInput.None;

        if (resource == OcclusionResource)
            return LightInput.Occlusion;

        for (var i = 0; i < gbufferTargetCount; i++)
        {
            if (resource == gbufferTargets[i].Resource)
            {
                gbufferIndex = i;
                return LightInput.GBuffer;
            }
        }

        D3D11_RESOURCE_DIMENSION dimension;
        ((ID3D11Resource*)resource)->GetType(&dimension);
        if (dimension == D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_BUFFER)
            return LightInput.TypeBuffer;
        if (dimension != D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D)
            return LightInput.None;

        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)resource)->GetDesc(&desc);
        var screenSized = gbufferTargetCount > 0 && desc.Width == gbufferTargets[0].Width && desc.Height == gbufferTargets[0].Height;
        return ClassifyTexture(desc.Format, screenSized, maskTargets.Contains(resource), frameTargets.Contains(resource));
    }

    // A texture the game drew into earlier in the frame is never kept as Static, or it would hold the frame it was
    // learnt in: the target of a lamp's mask draw is the mask whatever its size, any other one unknown.
    internal static LightInput ClassifyTexture(DXGI_FORMAT format, bool screenSized, bool maskTarget, bool drawnThisFrame)
    {
        if (maskTarget)
            return LightInput.ShadowMask;

        var depthFormat = format is DXGI_FORMAT.DXGI_FORMAT_R24G8_TYPELESS or DXGI_FORMAT.DXGI_FORMAT_R32G8X24_TYPELESS
            or DXGI_FORMAT.DXGI_FORMAT_R32_TYPELESS or DXGI_FORMAT.DXGI_FORMAT_R16_TYPELESS;
        if (screenSized)
        {
            if (format is DXGI_FORMAT.DXGI_FORMAT_R8_UNORM or DXGI_FORMAT.DXGI_FORMAT_R8_TYPELESS)
                return LightInput.ShadowMask;

            return depthFormat && format != DXGI_FORMAT.DXGI_FORMAT_R16_TYPELESS ? LightInput.Depth : LightInput.None;
        }

        if (depthFormat)
            return LightInput.OmniShadow;

        return drawnThisFrame ? LightInput.None : LightInput.Static;
    }

    private void ReleaseLightTemplate()
    {
        PointLightTemplate?.Release();
        PointLightTemplate = null;
        MaskedPointLightTemplate?.Release();
        MaskedPointLightTemplate = null;
        ShadowMaskTemplate?.Release();
        ShadowMaskTemplate = null;
        OmniLayout = null;
        triedMaskPs = 0;
        ShadowMaskFailure = string.Empty;
    }
}
