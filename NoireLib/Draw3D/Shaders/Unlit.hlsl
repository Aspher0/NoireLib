// Unlit shader. Variants: UNLIT_TEXTURED, UNLIT_INSTANCED, OPAQUE_DOMAIN, GAME_LIT (lit by the game's own lights).
#include "Common.hlsli"

struct VsIn
{
    float3 pos    : POSITION;
    float3 normal : NORMAL;      // unused, kept for one shared input layout
    float2 uv     : TEXCOORD0;
    float4 color  : COLOR0;
#ifdef UNLIT_INSTANCED
    // Instance world rows are untransposed. float4x4(r0..r3) builds logical rows directly.
    float4 i0 : IWORLD0; float4 i1 : IWORLD1; float4 i2 : IWORLD2; float4 i3 : IWORLD3;
    float4 iColor : ICOLOR;
#endif
};

struct PsIn
{
    float4 svPos  : SV_Position;
    float2 uv     : TEXCOORD0;
    float4 color  : COLOR0;
    float2 clipZW : TEXCOORD1;   // device depth = z / w
};

PsIn vs(VsIn v)
{
    PsIn o;
#ifdef UNLIT_INSTANCED
    float4x4 world = float4x4(v.i0, v.i1, v.i2, v.i3);
    float4 tint = v.iColor;
#else
    float4x4 world = World;
    float4 tint = float4(1, 1, 1, 1);
#endif
    float4 wp = mul(float4(v.pos, 1.0), world);
    o.svPos  = mul(wp, ViewProj);
    o.uv     = v.uv;
    o.color  = v.color * BaseColor * tint;
    o.clipZW = o.svPos.zw;
    return o;
}

float4 ps(PsIn i) : SV_Target
{
    float4 c = i.color;
#ifdef UNLIT_TEXTURED
    c *= BaseTex.Sample(BaseSamp, i.uv);
#endif
    // Params0: x = dash length, y = gap length, z = phase, w = phase speed, along uv.x in world units. x = 0 is solid.
    if (Params0.x > 0.0)
    {
        float period = Params0.x + max(Params0.y, 0.0);
        float along = fmod(i.uv.x + Params0.z + (Params0.w * EyePosTime.w), period);
        if (along < 0.0)
            along += period;
        if (along > Params0.x)
            discard;
    }

#ifdef GAME_LIT
    c.rgb = GameLitAt(i.svPos) + OverbrightPart(c.rgb);
#endif

#ifdef OPAQUE_DOMAIN
    // The Opaque bucket is unblended. Its alpha is how much of the layer covers the game there.
    float vis = LayerVisibility(DisplayUv(i.svPos), i.clipZW.y, 0.0, true);
    if (vis <= 0.0) discard;
    return float4(c.rgb * vis, vis);
#else
    c.a *= LayerVisibility(DisplayUv(i.svPos), i.clipZW.y, Params1.x, false);
    return float4(c.rgb * c.a, c.a);                     // premultiplied
#endif
}
