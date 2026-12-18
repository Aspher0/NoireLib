// Half-Lambert lit shader. Variants: LIT_TEXTURED, LIT_INSTANCED, OPAQUE_DOMAIN, GAME_LIT (lit by the game's own lights),
// INJECTED (with OPAQUE_DOMAIN: the companion of a mesh the game drew in its own G-buffer).
#include "Common.hlsli"

struct VsIn
{
    float3 pos    : POSITION;
    float3 normal : NORMAL;
    float2 uv     : TEXCOORD0;
    float4 color  : COLOR0;
#ifdef LIT_INSTANCED
    // Instance world rows are untransposed (see Unlit.hlsl).
    float4 i0 : IWORLD0; float4 i1 : IWORLD1; float4 i2 : IWORLD2; float4 i3 : IWORLD3;
    float4 iColor : ICOLOR;
#endif
};

struct PsIn
{
    float4 svPos       : SV_Position;
    float2 uv          : TEXCOORD0;
    float4 color       : COLOR0;
    float2 clipZW      : TEXCOORD1;
    float3 worldNormal : TEXCOORD2;
};

PsIn vs(VsIn v)
{
    PsIn o;
#ifdef LIT_INSTANCED
    float4x4 world = float4x4(v.i0, v.i1, v.i2, v.i3);
    float4 tint = v.iColor;
#else
    float4x4 world = World;
    float4 tint = float4(1, 1, 1, 1);
#endif
    float4 wp = mul(float4(v.pos, 1.0), world);
    o.svPos       = mul(wp, ViewProj);
    o.uv          = v.uv;
    o.color       = v.color * BaseColor * tint;
    // Exact for rotation and uniform scale only.
    o.worldNormal = mul(float4(v.normal, 0.0), world).xyz;
    o.clipZW      = o.svPos.zw;
    return o;
}

float4 ps(PsIn i) : SV_Target
{
    float4 c = i.color;
    float3 overbright = OverbrightPart(c.rgb);
#ifdef LIT_TEXTURED
    c *= BaseTex.Sample(BaseSamp, i.uv);
#endif
#ifdef GAME_LIT
    c.rgb = GameLitAt(i.svPos) + overbright;
#else
    float3 n = normalize(i.worldNormal);
    float ndl = dot(n, normalize(LightDirIntensity.xyz)) * 0.5 + 0.5;
    c.rgb = c.rgb * (Ambient.rgb * Ambient.a + LightColor.rgb * (ndl * ndl) * LightDirIntensity.w);
#endif

#if defined(OPAQUE_DOMAIN) && defined(INJECTED)
    // The game drew and lit this surface. Where it shows, only the colour above 1 is added over it; where the world
    // hides it, it is drawn at the material's hidden opacity, in the replay's light when there is one. The surface's own
    // depth is in the game's: the bias spans a pixel and a half of the surface's slope, so the edge where the world
    // starts hiding it leaves no band.
    float2 uv = DisplayUv(i.svPos);
    float slope = max(abs(ddx(i.clipZW.y)), abs(ddy(i.clipZW.y)));
    float selfBias = 1.5 * slope + 0.002 + i.clipZW.y * 0.0002;
    float shown = DepthVisibility(uv, i.clipZW.y - selfBias - Params3.y, 0.0) >= 0.5 ? 1.0 : 0.0;
    if (shown < 1.0 && !OccluderHides(uv))
        shown = 1.0;
    if (shown >= 1.0)
    {
        if (all(overbright <= 0.0))
            discard;
        return float4(overbright, 0.0);
    }

    float hidden = LayerVisibility(uv, i.clipZW.y, 0.0, true);
    if (hidden <= 0.0) discard;
    return float4(c.rgb * hidden, hidden);
#elif defined(OPAQUE_DOMAIN)
    // Unblended. Its alpha is how much of the layer covers the game there.
    float vis = LayerVisibility(DisplayUv(i.svPos), i.clipZW.y, 0.0, true);
    if (vis <= 0.0) discard;
    return float4(c.rgb * vis, vis);
#else
    c.a *= LayerVisibility(DisplayUv(i.svPos), i.clipZW.y, Params1.x, false);
    return float4(c.rgb * c.a, c.a);                     // premultiplied
#endif
}
