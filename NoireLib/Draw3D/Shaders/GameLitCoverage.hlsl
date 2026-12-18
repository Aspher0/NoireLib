// Marks the replay's colour where Draw3D's game-lit objects are: alpha 1 on every texel their depth covers. Drawn at
// device z 0, the cleared far plane in reversed-Z, so a LESS depth test passes only over a surface.
float4 vs(uint id : SV_VertexID) : SV_Position
{
    float2 uv = float2((id << 1) & 2, id & 2);
    return float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
}

float4 ps() : SV_Target
{
    return float4(0.0, 0.0, 0.0, 1.0);
}
