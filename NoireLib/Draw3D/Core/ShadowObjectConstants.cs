using System;
using System.Numerics;
using System.Runtime.InteropServices;
using TerraFX.Interop.DirectX;

namespace NoireLib.Draw3D.Core;

// The active queue fixes a caster's world matrix; only the projection mode can differ between groups.
internal sealed unsafe class ShadowObjectConstants : IDisposable
{
    private const int MaxCachedCasters = 128;
    private const int MaxNewBuffersPerFrame = 16;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Data
    {
        public Matrix4x4 World;
        public Vector4 Mode;
    }

    private struct Entry
    {
        public ID3D11Buffer* Buffer;
        public ulong Generation;
    }

    private readonly Entry[] entries;
    private ID3D11Device* poolDevice;
    private ulong generation = 1;
    private int newBufferBudget = MaxNewBuffersPerFrame;

    internal ShadowObjectConstants(int capacity = MaxCachedCasters)
        => entries = new Entry[2 * Math.Clamp(capacity, 0, MaxCachedCasters)];

    internal int Uploads { get; private set; }
    internal int Binds { get; private set; }

    internal void BeginFrame()
    {
        if (++generation == 0)
        {
            foreach (ref var entry in entries.AsSpan())
                entry.Generation = 0;
            generation = 1;
        }

        newBufferBudget = MaxNewBuffersPerFrame;
        Uploads = 0;
        Binds = 0;
    }

    internal void Bind(ID3D11Device* device, ID3D11DeviceContext* ctx, ID3D11Buffer* fallback, int activeIndex,
        float mode, in Matrix4x4 world, ref ID3D11Buffer* bound)
    {
        var buffer = Find(device, activeIndex, mode, out var reused);
        if (buffer == null)
            buffer = fallback;
        if (bound != buffer)
        {
            ctx->VSSetConstantBuffers(1, 1, &buffer);
            bound = buffer;
            Binds++;
        }

        if (!reused)
        {
            var data = new Data { World = Matrix4x4.Transpose(world), Mode = new Vector4(mode, 0f, 0f, 0f) };
            ctx->UpdateSubresource((ID3D11Resource*)buffer, 0, null, &data, 0, 0);
            Uploads++;
        }
    }

    private ID3D11Buffer* Find(ID3D11Device* device, int activeIndex, float mode, out bool reused)
    {
        reused = false;
        if ((uint)activeIndex >= (uint)(entries.Length / 2) || (mode != 0f && mode != 1f))
            return null;

        if (poolDevice != device)
        {
            if (poolDevice != null)
            {
                ReleasePool();
                newBufferBudget = 0;
            }
            poolDevice = device;
        }

        ref var entry = ref entries[(2 * activeIndex) + (int)mode];
        if (entry.Buffer == null)
        {
            if (newBufferBudget <= 0)
                return null;

            newBufferBudget--;
            var description = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)sizeof(Data),
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            };

            ID3D11Buffer* created = null;
            if (device->CreateBuffer(&description, null, &created) < 0 || created == null)
            {
                ComPtrUtil.Release(ref created);
                newBufferBudget = 0;
                return null;
            }
            entry.Buffer = created;
        }

        reused = entry.Generation == generation;
        entry.Generation = generation;
        return entry.Buffer;
    }

    private void ReleasePool()
    {
        foreach (ref var entry in entries.AsSpan())
        {
            ComPtrUtil.Release(ref entry.Buffer);
            entry.Generation = 0;
        }
    }

    public void Dispose()
    {
        ReleasePool();
        poolDevice = null;
    }
}
