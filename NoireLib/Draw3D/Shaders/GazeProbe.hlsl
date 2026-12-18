// Draws nothing. Counted by an occlusion query over an object already laid into a depth buffer of its own and
// tested for equality, so each pixel of its silhouette counts once.
// Params0: x = 1 to leave out the pixels the game world hides, y = 1 to leave out those another Draw3D object hides.
#include "Common.hlsli"

Texture2D LayerDepth : register(t2); // the scene pass's own depth, nearer = larger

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
    if (Params0.x > 0.5 && DepthVisibility(DisplayUv(i.svPos), i.clipZW.y, 0.0) < 0.5)
        discard;

    if (Params0.y > 0.5)
    {
        float nearest = LayerDepth.Load(int3(i.svPos.xy, 0)).r;
        if (nearest > (i.svPos.z * 1.002) + 1e-7)
            discard;
    }

    return float4(0.0, 0.0, 0.0, 0.0);
}
