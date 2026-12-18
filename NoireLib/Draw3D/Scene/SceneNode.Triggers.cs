using NoireLib.Helpers;
using System;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

public sealed partial class SceneNode
{
    // Framework thread, read by the render thread to draw the box.
    private TriggerVolumeOptions? triggerVolume;
    internal Action? TriggerEnter;
    internal Action? TriggerExit;
    private volatile bool triggerInside;

    private GazeOptions? gaze;
    internal Action? GazeEnter;
    internal Action? GazeExit;
    private volatile bool gazeInside;

    // Written by the render thread's measure, read by the framework tick.
    internal volatile float MeasuredVisibleFraction;
    internal volatile bool MeasuredAnyPixel;
    internal long GazeMeasuredFrame = -1;

    /// <summary>The node's trigger volume, null without one. Assigning applies from the next framework tick.</summary>
    public TriggerVolumeOptions? TriggerVolume
    {
        get => triggerVolume;
        set
        {
            triggerVolume = value;
            if (value != null)
                SceneTickService.RegisterTrigger(this);
            else
                triggerInside = false;
        }
    }

    /// <summary>When the node counts as looked at, null without a gaze trigger. Assigning applies from the next measure.</summary>
    public GazeOptions? Gaze
    {
        get => gaze;
        set
        {
            gaze = value;
            if (value != null)
                SceneTickService.RegisterTrigger(this);
            else
                gazeInside = false;
        }
    }

    /// <summary>True while the watched character stands inside the trigger volume.</summary>
    public bool IsInsideTrigger => triggerInside;

    /// <summary>True while enough of the node is visible on screen, as set up by <see cref="OnGaze"/>.</summary>
    public bool IsLookedAt => gazeInside;

    /// <summary>The share of the node's silhouette last measured as visible, from 0 to 1. 0 without a gaze trigger.</summary>
    public float VisibleFraction => MeasuredVisibleFraction;

    /// <summary>Gives the node an invisible box raising callbacks on the framework thread when a character walks into it and out of it. Fluent.</summary>
    /// <param name="onEnter">The character walked in.</param>
    /// <param name="onExit">The character walked out, or the node was destroyed or hidden with it inside.</param>
    /// <param name="options">The box, the body tested and how it is drawn, or null for a box fitted to the node's bounds.</param>
    /// <returns>This node.</returns>
    public SceneNode OnEnterVolume(Action onEnter, Action? onExit = null, TriggerVolumeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(onEnter);
        TriggerEnter = onEnter;
        TriggerExit = onExit;
        TriggerVolume = options ?? new TriggerVolumeOptions();
        return this;
    }

    /// <summary>Raises callbacks on the framework thread when enough of the node becomes visible on screen, and when it no longer is. Fluent.</summary>
    /// <param name="onEnter">Enough of the node became visible.</param>
    /// <param name="onExit">It no longer is, or the node was destroyed or hidden.</param>
    /// <param name="options">The share required and how it is measured, or null for any visible pixel.</param>
    /// <returns>This node.</returns>
    public SceneNode OnGaze(Action onEnter, Action? onExit = null, GazeOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(onEnter);
        GazeEnter = onEnter;
        GazeExit = onExit;
        Gaze = options ?? new GazeOptions();
        return this;
    }

    /// <summary>Removes the trigger volume and the gaze trigger without raising their exit callbacks. Fluent.</summary>
    /// <returns>This node.</returns>
    public SceneNode ClearTriggers()
    {
        triggerVolume = null;
        gaze = null;
        TriggerEnter = TriggerExit = null;
        GazeEnter = GazeExit = null;
        triggerInside = gazeInside = false;
        MeasuredVisibleFraction = 0f;
        MeasuredAnyPixel = false;
        return this;
    }

    internal bool HasTriggers => triggerVolume != null || gaze != null;

    // Caller holds GraphLock. The unit cube mapped onto the volume, padding included.
    internal bool TryGetTriggerBox(out Matrix4x4 box)
    {
        box = default;
        if (triggerVolume is not { } options)
            return false;

        if (!options.FitToBounds || !TryGetGroupBounds(out _, out box))
        {
            var size = Vector3.Max(Vector3.Abs(options.Size), new Vector3(1e-4f));
            box = Matrix4x4.CreateScale(size) * Matrix4x4.CreateTranslation(options.Center) * ResolveWorld();
        }

        box = TriggerMath.Pad(in box, options.Padding);
        return true;
    }

    // Framework thread.
    internal void UpdateTriggers(long frameId)
    {
        var gone = Destroyed || !ScenePickIndex.VisibleInTree(this);

        if (triggerVolume is { } volume)
        {
            var inside = false;
            if (!gone)
            {
                var subject = volume.Subject != null ? volume.Subject() : NoireService.ObjectTable.LocalPlayer;
                if (subject != null)
                {
                    Matrix4x4 box;
                    bool hasBox;
                    lock (Scene3D.GraphLock)
                        hasBox = TryGetTriggerBox(out box);

                    inside = hasBox && TriggerMath.BodyInsideBox(in box, subject.Position, CharacterBodyHelper.Height,
                        volume.Body == TriggerBody.Capsule ? CharacterBodyHelper.Radius : 0f);
                }
            }

            if (inside != triggerInside)
            {
                triggerInside = inside;
                Raise(inside ? TriggerEnter : TriggerExit, "volume");
            }
        }

        if (gaze is { } options)
        {
            // A measure older than a few intervals is of an object that stopped being measured.
            var fresh = frameId - GazeMeasuredFrame <= (Math.Max(1, options.Interval) * 4) + 4;
            var inside = !gone && fresh && MeasuredAnyPixel && MeasuredVisibleFraction >= Math.Clamp(options.VisibleFraction, 0f, 1f);
            if (inside != gazeInside)
            {
                gazeInside = inside;
                Raise(inside ? GazeEnter : GazeExit, "gaze");
            }
        }
    }

    private void Raise(Action? callback, string what)
    {
        try
        {
            callback?.Invoke();
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, $"A {what} trigger callback of node '{Name ?? "(unnamed)"}' threw.", "[Draw3D] ");
        }
    }
}
