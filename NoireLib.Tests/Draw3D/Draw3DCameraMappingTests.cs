using FluentAssertions;
using NoireLib.Draw3D.Core;
using System;
using System.Runtime.CompilerServices;
using Xunit;

namespace NoireLib.Tests;

/// <summary>Camera uploads stay paired with the latest successful map of the same resource in the same frame.</summary>
public class Draw3DCameraMappingTests
{
    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern void RememberMapping(CameraConstantCapture capture, nint resource, nint data);

    [UnsafeAccessor(UnsafeAccessorKind.Method)]
    private static extern nint TakeMapping(CameraConstantCapture capture, nint resource);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "statMapTableOverflows")]
    private static extern ref long Overflows(CameraConstantCapture capture);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "statMappingsDroppedAtPresent")]
    private static extern ref long Dropped(CameraConstantCapture capture);

    [Fact]
    public void TakeMapping_HoleBeforeRemap_ReturnsNewestAddressOnlyOnce()
    {
        using var capture = new CameraConstantCapture();
        RememberMapping(capture, 11, 101);
        RememberMapping(capture, 22, 202);
        RememberMapping(capture, 33, 303);
        TakeMapping(capture, 11).Should().Be((nint)101);

        RememberMapping(capture, 33, 333);
        TakeMapping(capture, 99).Should().Be((nint)0);
        TakeMapping(capture, 33).Should().Be((nint)333);
        TakeMapping(capture, 33).Should().Be((nint)0, "an older address must not survive the remap");
        TakeMapping(capture, 22).Should().Be((nint)202);
        TakeMapping(capture, 22).Should().Be((nint)0);
    }

    [Fact]
    public void RememberMapping_RefillAfterRemovingTailAndInterior_EvictsOnlyOldestStamp()
    {
        using var capture = new CameraConstantCapture();
        for (var i = 1; i <= 64; i++)
            RememberMapping(capture, i, 100 + i);

        TakeMapping(capture, 2).Should().Be((nint)102);
        TakeMapping(capture, 63).Should().Be((nint)163);
        RememberMapping(capture, 64, 264);
        TakeMapping(capture, 64).Should().Be((nint)264);
        for (var i = 65; i <= 67; i++)
            RememberMapping(capture, i, 100 + i);

        RememberMapping(capture, 1, 201);
        Overflows(capture).Should().Be(0);
        RememberMapping(capture, 68, 168);
        Overflows(capture).Should().Be(1);
        TakeMapping(capture, 3).Should().Be((nint)0);
        TakeMapping(capture, 1).Should().Be((nint)201);
        for (var i = 4; i <= 62; i++)
            TakeMapping(capture, i).Should().Be((nint)(100 + i));
        for (var i = 65; i <= 68; i++)
            TakeMapping(capture, i).Should().Be((nint)(100 + i));

        capture.OnFrameBoundary();
        Dropped(capture).Should().Be(0);
    }

    [Fact]
    public void OnFrameBoundary_HolesAndReusedPointers_DropsOnlyOutstandingMappings()
    {
        using var first = new CameraConstantCapture();
        using var second = new CameraConstantCapture();
        RememberMapping(first, 7, 70);
        RememberMapping(first, 8, 80);
        RememberMapping(first, 9, 90);
        RememberMapping(second, 7, 700);
        TakeMapping(first, 8).Should().Be((nint)80);

        first.OnFrameBoundary();
        first.OnFrameBoundary();
        Dropped(first).Should().Be(2);
        TakeMapping(first, 7).Should().Be((nint)0);
        TakeMapping(first, 9).Should().Be((nint)0);
        RememberMapping(first, 7, 71);
        TakeMapping(second, 7).Should().Be((nint)700);
        TakeMapping(first, 7).Should().Be((nint)71);
    }

    [Fact]
    public void TakeMapping_RepeatedMissAndReuse_AllocatesNothing()
    {
        using var capture = new CameraConstantCapture();
        for (var i = 0; i < 16; i++)
        {
            RememberMapping(capture, 1, 2);
            TakeMapping(capture, 1);
            TakeMapping(capture, 2);
        }

        nint total = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 256; i++)
        {
            total += TakeMapping(capture, 3);
            RememberMapping(capture, 1, 2);
            total += TakeMapping(capture, 1);
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        total.Should().Be((nint)512);
        allocated.Should().Be(0);
    }
}
