// Draws nothing. A pixel the game world hides is discarded, so an occlusion query around the draw counts
// only the pixels of a bounding box that the world leaves visible.
#include "Common.hlsli"

struct VsIn
{
    float3 pos    : POSITION;
    float3 normal : NORMAL;
    float2 uv     : TEXCOORD0;
    float4 color  : COLOR0;
};

struct PsIn
{
    float4 svPos  : SV_Position;
    float2 clipZW : TEXCOORD0;
};

PsIn vs(VsIn v)
{
    PsIn o;
    float4 wp = mul(float4(v.pos, 1.0), World);
    o.svPos  = mul(wp, ViewProj);
    o.clipZW = o.svPos.zw;
    return o;
}

float4 ps(PsIn i) : SV_Target
{
    if (DepthVisibility(DisplayUv(i.svPos), i.clipZW.y, 0.0) < 0.5)
        discard;

    return float4(0.0, 0.0, 0.0, 0.0);
}
