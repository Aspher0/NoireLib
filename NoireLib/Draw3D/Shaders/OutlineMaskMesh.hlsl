// Outline mask of a mesh's full silhouette, without occlusion.
// SV_Target0: rgb = outline colour, a = coverage. SV_Target1: r = 1 where in front of the game world.
#include "Common.hlsli"

struct VsIn
{
    float3 pos    : POSITION;
    float3 normal : NORMAL;
    float2 uv     : TEXCOORD0;
    float4 color  : COLOR0;
#ifdef INSTANCED
    // Instance world rows are untransposed (see Unlit.hlsl).
    float4 i0 : IWORLD0; float4 i1 : IWORLD1; float4 i2 : IWORLD2; float4 i3 : IWORLD3;
    float4 iColor : ICOLOR;
#endif
};

struct PsIn
{
    float4 svPos  : SV_Position;
    float2 clipZW : TEXCOORD0;
};

struct MaskOut
{
    float4 color : SV_Target0;
    float  vis   : SV_Target1;
};

PsIn vs(VsIn v)
{
    PsIn o;
#ifdef INSTANCED
    float4x4 world = float4x4(v.i0, v.i1, v.i2, v.i3);
#else
    float4x4 world = World;
#endif
    float4 wp = mul(float4(v.pos, 1.0), world);
    o.svPos  = mul(wp, ViewProj);
    o.clipZW = o.svPos.zw;
    return o;
}

// 1 when the mesh is in the game's G-buffer, so in the depth it is tested against.
#define InGameDepth Params2.x

MaskOut ps(PsIn i)
{
    MaskOut o;
    o.color = float4(BaseColor.rgb, BaseColor.a);

    // The game's depth holds a mesh it drew in its jittered grid. At a silhouette the surface's slope turns that
    // offset into a depth gap: the bias spans a pixel and a half of the slope, as Lit's injected companion does.
    float bias = 0.0;
    if (InGameDepth > 0.5)
    {
        float slope = max(abs(ddx(i.clipZW.y)), abs(ddy(i.clipZW.y)));
        bias = 1.5 * slope + 0.002 + i.clipZW.y * 0.0002;
    }

    // A null depth SRV, an x-ray outline, reads visible everywhere.
    o.vis = DepthVisibility(DisplayUv(i.svPos), i.clipZW.y - bias, 0.0) >= 0.5 ? 1.0 : 0.0;
    return o;
}
