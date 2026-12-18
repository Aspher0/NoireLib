using System;
using System.Diagnostics;
using System.Threading;
using TerraFX.Interop.DirectX;
using static TerraFX.Interop.DirectX.DXGI_FORMAT;

namespace NoireLib.Draw3D.Core;

internal sealed class ReplayPerfMeter
{
    internal const int Cadence = 16;
    private readonly object publicationGate = new();
    private bool enabled;
    private int epoch;
    private int renderEpoch = -1;
    private bool sawBoundary;
    private FrameSlot even;
    private FrameSlot odd;
    private Draw3DReplayPerformance? published;
    private Draw3DReplayPerformance? publishedTimed;

    private struct FrameSlot
    {
        internal bool Valid;
        internal int Stamp;
        internal bool CaptureClosed;
        internal int CapturedRecords;
        internal int CaptureCalls;
        internal long CaptureTicks;
        internal bool TimedCapture;
        internal Draw3DReplayCopies Constants;
        internal Draw3DReplayCopies NativeTextures;
        internal Draw3DReplayLayerCost Opaque;
        internal Draw3DReplayLayerCost Translucent;
        internal Draw3DReplayLayerCost Decal;
    }

    internal bool Enabled
    {
        get => Volatile.Read(ref enabled);
        set
        {
            lock (publicationGate)
            {
                if (enabled == value)
                    return;

                Volatile.Write(ref enabled, value);
                ForgetPublished();
            }
        }
    }

    internal void ResetCapture()
    {
        lock (publicationGate)
            ForgetPublished();
    }

    private void ForgetPublished()
    {
        Interlocked.Increment(ref epoch);
        published = null;
        publishedTimed = null;
    }

    internal Draw3DReplayMeasurements? Read()
    {
        if (!Enabled)
            return null;

        lock (publicationGate)
            return published is { } latest ? new Draw3DReplayMeasurements(latest, publishedTimed) : null;
    }

    internal static bool IsSampled(int captureStamp) => (captureStamp & (Cadence - 1)) == 0;

    private bool SyncGeneration()
    {
        if (!Enabled)
            return false;

        var generation = Volatile.Read(ref epoch);
        if (renderEpoch != generation)
        {
            even = default;
            odd = default;
            sawBoundary = false;
            renderEpoch = generation;
        }

        return true;
    }

    private ref FrameSlot Slot(int captureStamp) => ref ((captureStamp & 1) == 0 ? ref even : ref odd);

    private ref FrameSlot Prepare(int captureStamp)
    {
        ref var slot = ref Slot(captureStamp);
        if (!slot.Valid || slot.Stamp != captureStamp)
            slot = new FrameSlot { Stamp = captureStamp, Valid = true };
        return ref slot;
    }

    internal void NoteCaptureDraw(int frameStamp, long? elapsedTicks)
    {
        if (!SyncGeneration())
            return;

        ref var slot = ref Prepare(frameStamp);
        slot.CaptureCalls++;
        if (elapsedTicks is { } elapsed)
        {
            slot.CaptureTicks += elapsed;
            slot.TimedCapture = true;
        }
    }

    internal void NoteConstantCopy(int frameStamp, uint bytes)
    {
        if (SyncGeneration())
            AddCopy(ref Prepare(frameStamp).Constants, bytes);
    }

    internal void NoteNativeTextureCopy(int frameStamp, in D3D11_TEXTURE2D_DESC desc)
    {
        if (SyncGeneration())
            AddCopy(ref Prepare(frameStamp).NativeTextures, LogicalBytes(in desc));
    }

    internal void NoteReplay(int requestedStamp, int executionStamp, int? actualCaptureStamp, int layer,
        int recordedDraws, bool submitted, Draw3DReplayCopies copies, long? ticks)
    {
        if (!SyncGeneration())
            return;

        ref var slot = ref Prepare(requestedStamp);
        ref var prior = ref SelectLayer(ref slot, layer);
        var reads = prior.CaptureReadAttempts + (actualCaptureStamp == requestedStamp ? 1 : 0);
        var cpu = ticks is { } elapsed ? (prior.RenderThreadMs ?? 0) + ToMilliseconds(elapsed) : prior.RenderThreadMs;
        prior = new Draw3DReplayLayerCost(prior.Attempts + 1, reads, reads > 0 ? requestedStamp : null,
            prior.FirstExecutionStamp ?? executionStamp, executionStamp, prior.RecordedDraws + recordedDraws,
            prior.SubmittedDraws + (submitted ? recordedDraws : 0), Add(prior.RecordedCopies, copies),
            submitted ? Add(prior.SubmittedCopies, copies) : prior.SubmittedCopies, cpu);
    }

    private static ref Draw3DReplayLayerCost SelectLayer(ref FrameSlot slot, int layer)
    {
        if (layer == 0)
            return ref slot.Opaque;
        if (layer == 1)
            return ref slot.Translucent;
        return ref slot.Decal;
    }

    internal void CloseCapture(int frameStamp, int records)
    {
        if (!SyncGeneration())
            return;

        ref var slot = ref Prepare(frameStamp);
        slot.CaptureClosed = true;
        slot.CapturedRecords = records;
    }

    internal void PublishPresent(int completedCaptureStamp)
    {
        if (!SyncGeneration())
            return;

        ref var slot = ref Slot(completedCaptureStamp);
        if (!slot.Valid || slot.Stamp != completedCaptureStamp || !slot.CaptureClosed)
            return;

        // A post-boundary replay can target the closed capture until the draw callback returns.
        slot.CaptureClosed = false;
        if (!sawBoundary)
        {
            sawBoundary = true;
            return;
        }

        var result = new Draw3DReplayPerformance(completedCaptureStamp, slot.CaptureCalls, slot.CapturedRecords,
            slot.TimedCapture ? ToMilliseconds(slot.CaptureTicks) : null, slot.Constants, slot.NativeTextures,
            slot.Opaque, slot.Translucent, slot.Decal);

        lock (publicationGate)
        {
            if (enabled && renderEpoch == epoch)
            {
                published = result;
                if (slot.TimedCapture || slot.Opaque.RenderThreadMs.HasValue || slot.Translucent.RenderThreadMs.HasValue || slot.Decal.RenderThreadMs.HasValue)
                    publishedTimed = result;
            }
        }
    }


    internal static void AddTextureCopy(ref Draw3DReplayCopies tally, in D3D11_TEXTURE2D_DESC desc)
        => AddCopy(ref tally, LogicalBytes(in desc));

    private static void AddCopy(ref Draw3DReplayCopies tally, long? bytes)
        => tally = new Draw3DReplayCopies(tally.Calls + 1, tally.KnownBytes + bytes.GetValueOrDefault(),
            tally.UnknownSizeCalls + (bytes.HasValue ? 0 : 1));

    private static Draw3DReplayCopies Add(Draw3DReplayCopies first, Draw3DReplayCopies second)
        => new(first.Calls + second.Calls, first.KnownBytes + second.KnownBytes, first.UnknownSizeCalls + second.UnknownSizeCalls);

    private static double ToMilliseconds(long ticks) => ticks * (1000d / Stopwatch.Frequency);

    internal static long? LogicalBytes(in D3D11_TEXTURE2D_DESC desc)
    {
        int bytesPerPixel = desc.Format switch
        {
            DXGI_FORMAT_R8_UNORM or DXGI_FORMAT_R8_UINT => 1,
            DXGI_FORMAT_R16_TYPELESS or DXGI_FORMAT_R16_FLOAT or DXGI_FORMAT_R16_UNORM or DXGI_FORMAT_D16_UNORM
                or DXGI_FORMAT_R8G8_UNORM => 2,
            DXGI_FORMAT_R32_TYPELESS or DXGI_FORMAT_R32_FLOAT or DXGI_FORMAT_D32_FLOAT or DXGI_FORMAT_R11G11B10_FLOAT
                or DXGI_FORMAT_R24G8_TYPELESS or DXGI_FORMAT_D24_UNORM_S8_UINT or DXGI_FORMAT_R24_UNORM_X8_TYPELESS
                or DXGI_FORMAT_R8G8B8A8_TYPELESS or DXGI_FORMAT_R8G8B8A8_UNORM or DXGI_FORMAT_R8G8B8A8_UNORM_SRGB
                or DXGI_FORMAT_B8G8R8A8_UNORM or DXGI_FORMAT_R16G16_FLOAT or DXGI_FORMAT_R10G10B10A2_UNORM => 4,
            DXGI_FORMAT_R16G16B16A16_FLOAT or DXGI_FORMAT_R16G16B16A16_UNORM or DXGI_FORMAT_R32G32_FLOAT
                or DXGI_FORMAT_R32G8X24_TYPELESS or DXGI_FORMAT_D32_FLOAT_S8X24_UINT => 8,
            DXGI_FORMAT_R32G32B32A32_FLOAT => 16,
            _ => 0,
        };

        if (bytesPerPixel == 0 || desc.Width == 0 || desc.Height == 0 || desc.MipLevels is 0 or > 32
            || desc.ArraySize == 0 || desc.SampleDesc.Count == 0)
            return null;

        long pixels = 0;
        var width = desc.Width;
        var height = desc.Height;
        for (var i = 0u; i < desc.MipLevels; i++)
        {
            pixels += (long)width * height;
            width = Math.Max(1u, width >> 1);
            height = Math.Max(1u, height >> 1);
        }

        return pixels * bytesPerPixel * desc.ArraySize * desc.SampleDesc.Count;
    }
}
