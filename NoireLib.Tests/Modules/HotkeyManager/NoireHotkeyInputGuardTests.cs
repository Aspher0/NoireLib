using NoireLib.Helpers;
using NoireLib.HotkeyManager;
using Xunit;

namespace NoireLib.Tests;

public sealed class NoireHotkeyInputGuardTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CaptureDiscardsQueuedTriggersAndWaitsForSharedKeyRelease(bool cancelled)
    {
        using var manager = new NoireHotkeyManager(active: false, enableLogging: false, shouldSaveKeybinds: false);
        var calls = 0;
        var first = CreateEntry("first", () => calls++);
        var second = CreateEntry("second", () => calls++);
        var bindingTarget = CreateEntry("target", () => calls++);
        bindingTarget.Binding = new HotkeyBinding(0x4E);
        Assert.True(manager.RegisterHotkey(first));
        Assert.True(manager.RegisterHotkey(second));
        Assert.True(manager.RegisterHotkey(bindingTarget));

        manager.QueueTrigger(first);
        manager.QueueTrigger(second);
        Assert.True(manager.StartListening(bindingTarget.Id));
        manager.DrainPendingTriggers();
        Assert.Equal(0, calls);

        if (!cancelled)
            Assert.True(manager.SetHotkeyBinding(bindingTarget.Id, first.Binding));
        Assert.Equal(cancelled ? 0x4E : 0x4D, bindingTarget.Binding.VkCode);
        manager.StopListening(cancelled);
        var epoch = manager.CaptureEpoch;
        manager.ObserveCaptureRelease(epoch, keysHeld: true);
        manager.QueueTrigger(first);
        manager.QueueTrigger(second);
        manager.DrainPendingTriggers();
        Assert.Equal(0, calls);

        manager.ObserveCaptureRelease(epoch, keysHeld: false);
        manager.QueueTrigger(first);
        manager.QueueTrigger(second);
        manager.DrainPendingTriggers();
        Assert.Equal(2, calls);
    }

    [Fact]
    public void OldReleaseSampleCannotOpenANewerCapture()
    {
        using var manager = new NoireHotkeyManager(active: false, enableLogging: false, shouldSaveKeybinds: false);
        var calls = 0;
        var entry = CreateEntry("shared", () => calls++);
        Assert.True(manager.RegisterHotkey(entry));
        Assert.True(manager.StartListening(entry.Id));
        var old = manager.CaptureEpoch;
        manager.StopListening();
        Assert.True(manager.StartListening(entry.Id));
        manager.StopListening();

        manager.ObserveCaptureRelease(old, keysHeld: false);
        manager.QueueTrigger(entry);
        manager.DrainPendingTriggers();
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ImGuiFocusBlocksOnlyOptedInEntriesAndLatchesHeldKeys()
    {
        using var manager = new NoireHotkeyManager(active: false, enableLogging: false, shouldSaveKeybinds: false);
        var allowedCalls = 0;
        var protectedCalls = 0;
        var allowed = CreateEntry("allowed", () => allowedCalls++);
        var guarded = CreateEntry("guarded", () => protectedCalls++);
        guarded.BlockWhenTextInputActive = false;
        guarded.BlockWhenImGuiTextInputActive = true;
        Assert.True(manager.RegisterHotkey(allowed));
        Assert.True(manager.RegisterHotkey(guarded));

        manager.QueueTrigger(guarded);
        manager.ObserveImGuiTextInput(true);
        Assert.True(manager.BlocksForImGui(guarded, manager.ImGuiInput, physicalDown: true));
        Assert.False(manager.BlocksForImGui(allowed, manager.ImGuiInput, physicalDown: true));
        manager.QueueTrigger(allowed);
        manager.DrainPendingTriggers();
        Assert.Equal(1, allowedCalls);
        Assert.Equal(0, protectedCalls);

        manager.ObserveImGuiTextInput(false);
        Assert.True(manager.BlocksForImGui(guarded, manager.ImGuiInput, physicalDown: true));
        Assert.False(manager.BlocksForImGui(guarded, manager.ImGuiInput, physicalDown: false));
        manager.QueueTrigger(guarded);
        manager.DrainPendingTriggers();
        Assert.Equal(1, protectedCalls);
    }

    [Fact]
    public void ImGuiFocusPulseBetweenTicksCannotReleaseQueuedOrHeldInput()
    {
        using var manager = new NoireHotkeyManager(active: false, enableLogging: false, shouldSaveKeybinds: false);
        var calls = 0;
        var entry = CreateEntry("guarded", () => calls++);
        entry.BlockWhenImGuiTextInputActive = true;
        Assert.True(manager.RegisterHotkey(entry));
        manager.QueueTrigger(entry);

        manager.ObserveImGuiTextInput(true);
        manager.ObserveImGuiTextInput(false);
        Assert.True(manager.BlocksForImGui(entry, manager.ImGuiInput, physicalDown: true));
        manager.DrainPendingTriggers();
        Assert.Equal(0, calls);
    }

    [Fact]
    public void ImGuiProtectionPersistsWithoutChangingTheNativeTypingOption()
    {
        var entry = new HotkeyEntry { BlockWhenTextInputActive = false, BlockWhenImGuiTextInputActive = true };
        var restored = new HotkeyEntry();
        PersistedHotkey.FromEntry(entry).ApplyTo(restored);

        Assert.False(restored.BlockWhenTextInputActive);
        Assert.True(restored.BlockWhenImGuiTextInputActive);
        Assert.False(new PersistedHotkey().BlockWhenImGuiTextInputActive);
    }

    [Theory]
    [InlineData(0x21u, "!")]
    [InlineData(0x8000005Eu, "^")]
    [InlineData(0u, null)]
    [InlineData(0x20u, null)]
    [InlineData(0xD800u, null)]
    public void LayoutPrintableGlyphsArePreserved(uint mapped, string? expected)
        => Assert.Equal(expected, KeyboardLayoutLabels.Printable(mapped));

    [Theory]
    [InlineData(0x60, "Num 0")]
    [InlineData(0x69, "Num 9")]
    [InlineData(0x6B, "Num +")]
    [InlineData(0x2B, null)]
    public void NumpadLabelsRemainDistinct(int vkCode, string? expected)
        => Assert.Equal(expected, KeyboardLayoutLabels.NumberPad(vkCode));

    [Fact]
    public void UnknownOemGlyphHasDistinctFallback()
        => Assert.Equal("Key 0xDF", KeyboardLayoutLabels.Fallback(0xDF, "OEM_8"));

    private static HotkeyEntry CreateEntry(string id, System.Action callback)
        => new(id, id, new HotkeyBinding(0x4D), callback, true, HotkeyActivationMode.Pressed);
}