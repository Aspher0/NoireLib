using System;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// The GPU time of one stretch of commands, measured at most once per frame with its own disjoint query. Results arrive
// a few frames later; LastMs keeps the latest. Render thread only.
internal sealed unsafe class GpuSectionTimer : IDisposable
{
    private const int RingDepth = 4;

    private readonly ComPtr<ID3D11Query>[] disjoint = new ComPtr<ID3D11Query>[RingDepth];
    private readonly ComPtr<ID3D11Query>[] start = new ComPtr<ID3D11Query>[RingDepth];
    private readonly ComPtr<ID3D11Query>[] end = new ComPtr<ID3D11Query>[RingDepth];
    private readonly bool[] inFlight = new bool[RingDepth];
    private int writeIndex;
    private bool created;
    private bool open;

    public float LastMs { get; private set; }

    public void Begin(ID3D11Device* device, ID3D11DeviceContext* ctx)
    {
        if (open)
            return;

        if (!created)
        {
            created = true;
            var disjointDesc = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_TIMESTAMP_DISJOINT };
            var stampDesc = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_TIMESTAMP };
            for (var i = 0; i < RingDepth; i++)
            {
                device->CreateQuery(&disjointDesc, disjoint[i].GetAddressOf());
                device->CreateQuery(&stampDesc, start[i].GetAddressOf());
                device->CreateQuery(&stampDesc, end[i].GetAddressOf());
            }
        }

        for (var i = 0; i < RingDepth; i++)
        {
            if (inFlight[i])
                TryResolve(ctx, i);
        }

        if (disjoint[writeIndex].Get() == null || start[writeIndex].Get() == null || end[writeIndex].Get() == null || inFlight[writeIndex])
            return;

        ctx->Begin((ID3D11Asynchronous*)disjoint[writeIndex].Get());
        ctx->End((ID3D11Asynchronous*)start[writeIndex].Get());
        open = true;
    }

    public void End(ID3D11DeviceContext* ctx)
    {
        if (!open)
            return;

        open = false;
        ctx->End((ID3D11Asynchronous*)end[writeIndex].Get());
        ctx->End((ID3D11Asynchronous*)disjoint[writeIndex].Get());
        inFlight[writeIndex] = true;
        writeIndex = (writeIndex + 1) % RingDepth;
    }

    private void TryResolve(ID3D11DeviceContext* ctx, int index)
    {
        const uint DoNotFlush = 1;

        D3D11_QUERY_DATA_TIMESTAMP_DISJOINT data;
        ulong from, to;
        if (ctx->GetData((ID3D11Asynchronous*)disjoint[index].Get(), &data, (uint)sizeof(D3D11_QUERY_DATA_TIMESTAMP_DISJOINT), DoNotFlush) != 0
            || ctx->GetData((ID3D11Asynchronous*)start[index].Get(), &from, sizeof(ulong), DoNotFlush) != 0
            || ctx->GetData((ID3D11Asynchronous*)end[index].Get(), &to, sizeof(ulong), DoNotFlush) != 0)
            return;

        inFlight[index] = false;
        if (!data.Disjoint && data.Frequency != 0)
            LastMs = (float)((to - from) * 1000.0 / data.Frequency);
    }

    public void Dispose()
    {
        for (var i = 0; i < RingDepth; i++)
        {
            disjoint[i].Dispose();
            start[i].Dispose();
            end[i].Dispose();
        }
    }
}
