// Depth of the game's world and of Draw3D's casters into one face of a Draw3D light's shadow map: positions only.
cbuffer ShadowDepthCB : register(b0)
{
    float4x4 WorldToClip;   // transposed on the CPU
};

float4 vs(float3 pos : POSITION) : SV_Position
{
    return mul(float4(pos, 1.0), WorldToClip);
}

// Never bound: depth only.
float4 ps(float4 svPos : SV_Position) : SV_Target
{
    return float4(0.0, 0.0, 0.0, 0.0);
}
