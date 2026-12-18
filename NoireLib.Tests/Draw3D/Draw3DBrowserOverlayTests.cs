using FluentAssertions;
using NoireLib.Browser.Internal;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Core;
using NoireLib.Draw3D.Im;
using NoireLib.Draw3D.Interaction;
using NoireLib.Draw3D.Interaction.Gizmo;
using NoireLib.Draw3D.Scene;
using System;
using System.Numerics;
using System.Reflection;
using Xunit;

namespace NoireLib.Tests;

/// <summary>Serializes tests using the shared interaction registry.</summary>
[CollectionDefinition("Draw3DBrowserOverlay", DisableParallelization = true)]
public sealed class Draw3DBrowserOverlayCollection;

/// <summary>Browser input stays registered without requesting a render overlay or game-light capture.</summary>
[Collection("Draw3DBrowserOverlay")]
public class Draw3DBrowserOverlayTests
{
    private const BindingFlags StaticPrivate = BindingFlags.Static | BindingFlags.NonPublic;

    [Fact]
    public void WantsGameLightingCapture_WarmBrowserOnly_StaysIdleUntilCustomWork()
    {
        using var session = new Session();
        var client = new CustomOverlay();
        var wantsLighting = typeof(NoireDraw3D).GetMethod("WantsGameLightingCapture", StaticPrivate)!.CreateDelegate<Func<bool>>();

        NoireInteract.RegisterInteractor(session.Pointer);
        wantsLighting().Should().BeFalse("warming the browser has no geometry to light");
        NoireInteract.RegisterInteractor(client);
        try
        {
            wantsLighting().Should().BeTrue("the first custom overlay may submit game-lit commands");
            client.ActiveReads.Should().Be(0, "prewarm cannot poll input clients");
            session.Overlay(default);
            client.DrawCount.Should().Be(1);
            client.Commands.HasPending.Should().BeTrue();
        }
        finally
        {
            NoireInteract.UnregisterInteractor(client);
        }

        wantsLighting().Should().BeFalse();
    }

    [Fact]
    public void NeedsPreUiContext_InputOnlyDispatcher_DoesNotMaskOtherSubscribersOrGizmos()
    {
        using var session = new Session();
        using var tap = new RenderTargetTap();
        tap.SetInjection(true);
        using var scene = new Scene3D("Main");
        var commands = new ImDraw3D();
        bool NeedsContext(Action<FrameContext> overlay)
            => NoireDraw3D.NeedsPreUiContext([scene], [], commands, tap, null, true, overlay);

        NeedsContext(session.Overlay).Should().BeFalse();
        NeedsContext(session.Overlay + OtherOverlay).Should().BeTrue();
        NeedsContext(OtherOverlay + session.Overlay).Should().BeTrue();
        using (var gizmo = new NoireGizmo())
        {
            NeedsContext(session.Overlay).Should().BeTrue("the native gizmo can submit render-time geometry");
            NoireInteract.MaySubmitCustomOverlay().Should().BeFalse();
        }

        NeedsContext(session.Overlay).Should().BeFalse();
        scene.CreateNode("lamp").SetLight(new SceneLight());
        NeedsContext(session.Overlay).Should().BeTrue();
        GameLightingDemand.RequiresCapture([scene], true, false, false, false, false).Should().BeTrue();
    }

    [Fact]
    public void BrowserPointer_RenderCallback_UsesTheEmptyInterfaceDefault()
    {
        var map = typeof(BrowserPointer).GetInterfaceMap(typeof(IPointerInteractor));
        var index = Array.FindIndex(map.InterfaceMethods, method => method.Name == nameof(IPointerInteractor.DrawOverlay));
        map.TargetMethods[index].DeclaringType.Should().Be(typeof(IPointerInteractor),
            "a browser with its own render callback must participate in overlay demand");
    }

    private static void OtherOverlay(FrameContext frame)
    {
    }

    private sealed class Session : IDisposable
    {
        private readonly FieldInfo registered = typeof(NoireInteract).GetField("overlayHookRegistered", StaticPrivate)!;
        private readonly bool previous;

        public readonly BrowserPointer Pointer = new();
        public readonly Action<FrameContext> Overlay = typeof(NoireInteract).GetMethod("DrawOverlayInteractors", StaticPrivate)!
            .CreateDelegate<Action<FrameContext>>();

        public Session()
        {
            previous = (bool)registered.GetValue(null)!;
            NoireInteract.RegisterInteractor(Pointer);
            // Without a UI host, install only the dispatcher's registration flag.
            registered.SetValue(null, true);
        }

        public void Dispose()
        {
            NoireInteract.UnregisterInteractor(Pointer);
            registered.SetValue(null, previous);
            Overlay(default);
        }
    }

    private sealed class CustomOverlay : IPointerInteractor
    {
        public readonly ImDraw3D Commands = new();
        public int ActiveReads { get; private set; }
        public int DrawCount { get; private set; }
        public int Priority => 0;

        public bool Active
        {
            get
            {
                ActiveReads++;
                return true;
            }
        }

        public void DrawOverlay(in FrameContext frame)
        {
            DrawCount++;
            Commands.DrawCircle(default, 1, default);
        }

        public bool HitTest(Vector3 origin, Vector3 direction, Vector2 screen, in FrameContext frame, out object token, out float distance, out Vector3 hit)
            => throw new InvalidOperationException();

        public bool OwnsToken(object token) => throw new InvalidOperationException();
        public void OnHoverEnter(object token) => throw new InvalidOperationException();
        public void OnHoverExit(object token) => throw new InvalidOperationException();
        public void OnClick(object token, MouseButton button) => throw new InvalidOperationException();
        public void OnDragStart(object token, DragContext context) => throw new InvalidOperationException();
        public void OnDrag(object token, DragContext context) => throw new InvalidOperationException();
        public void OnDragEnd(object token, DragContext context) => throw new InvalidOperationException();
        public void Draw(in FrameContext frame, object? hovered) => throw new InvalidOperationException();
    }
}
