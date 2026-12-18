// The pixels a Draw3D light covers: a sphere around its range, drawn by its back faces so the camera may stand inside.
// The game's own light shader replaces the pixel stage and discards what lies outside the range.
#include "Common.hlsli"

struct VsIn
{
    float3 pos     : POSITION;
    float3 normal  : NORMAL;
    float2 uv      : TEXCOORD0;
    float4 color   : COLOR0;
    float4 tangent : TANGENT;
};

float4 vs(VsIn v) : SV_Position
{
    return mul(mul(float4(v.pos, 1.0), World), ViewProj);
}

// Never bound: the game's light pixel shader runs in its place.
float4 ps(float4 svPos : SV_Position) : SV_Target
{
    return float4(0.0, 0.0, 0.0, 0.0);
}
