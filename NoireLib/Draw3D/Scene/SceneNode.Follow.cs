using Dalamud.Game.ClientState.Objects.Types;
using NoireLib.Helpers;
using System;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

public sealed partial class SceneNode
{
    // Game thread.
    internal Func<IGameObject?>? FollowTarget;
    internal bool FollowHid;

    // The read taken on the game thread just before the frame is handed to the render thread, consumed by that render.
    private readonly object followSync = new();
    private FollowRead followPending;
    private bool followPendingValid;

    private struct FollowRead
    {
        public bool Present;
        public Vector3 Position;
        public Quaternion Rotation;
    }

    private FollowOptions followOptions = new();

    // Where the node was last put, and the frame it was placed in. A node found elsewhere was moved by hand.
    private bool followPlaced;
    private Vector3 followWrittenPosition;
    private Quaternion followWrittenRotation;
    private Vector3 followFramePosition;
    private Quaternion followFrameRotation = Quaternion.Identity;

    /// <summary>True while the node follows a game object.</summary>
    public bool IsFollowing => FollowTarget != null;

    /// <summary>
    /// How the node follows, applied from the next frame. Moving or turning a following node, by the gizmo
    /// or by its transform, rewrites <see cref="FollowOptions.Offset"/> and <see cref="FollowOptions.Rotation"/>.
    /// </summary>
    public FollowOptions FollowOptions
    {
        get => followOptions;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (Scene3D.GraphLock)
            {
                followOptions = value;
                followPlaced = false; // the node goes where the new options say, wherever it stands
            }
        }
    }

    /// <summary>Anchors the node to a game object, placed again every frame. Fluent.</summary>
    /// <param name="target">The object to follow.</param>
    /// <param name="options">The bone, offset and rotation, or null to sit on the skeleton's root.</param>
    /// <returns>This node.</returns>
    public SceneNode Follow(IGameObject target, FollowOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        var id = target.GameObjectId;
        var index = target.ObjectIndex;
        return Follow(() => ResolveSame(id, index), options);
    }

    /// <summary>Anchors the node to whatever the resolver returns each frame, such as the current target. Fluent.</summary>
    /// <param name="target">Returns the object to follow, or null for none.</param>
    /// <param name="options">The bone, offset and rotation, or null to sit on the skeleton's root.</param>
    /// <returns>This node.</returns>
    public SceneNode Follow(Func<IGameObject?> target, FollowOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        FollowOptions = options ?? new FollowOptions();
        FollowTarget = target;
        SceneTickService.RegisterFollower(this);
        return this;
    }

    /// <summary>Stops following, leaving the node where it stands. Fluent.</summary>
    /// <returns>This node.</returns>
    public SceneNode StopFollowing()
    {
        FollowTarget = null;
        followPlaced = false;
        if (FollowHid)
        {
            FollowHid = false;
            Visible = true;
        }

        return this;
    }

    // The table slot may hold another object by the time it is read again.
    private static IGameObject? ResolveSame(ulong gameObjectId, ushort index)
    {
        var table = NoireService.ObjectTable;
        if (index < table.Length && table[index] is { } atSlot && atSlot.GameObjectId == gameObjectId)
            return atSlot;

        foreach (var obj in table)
        {
            if (obj != null && obj.GameObjectId == gameObjectId)
                return obj;
        }

        return null;
    }

    // Game thread. Reads and places at once: the tick while nothing renders, or the render when it runs on this thread.
    internal void FollowNow()
    {
        if (TryReadFollowed(out var read))
            Place(in read);
    }

    // The nodes between a follower and a node under it, gathered on the game thread only.
    private static readonly System.Collections.Generic.List<SceneNode> PredictChain = new();

    // Game thread, at Present: the world this node draws with in the frame about to be rendered. That render places
    // a follower from the pose sampled now; work queued now for the same frame (the game's G-buffer and shadow passes)
    // reads the pose here rather than the placement the last render left.
    internal Matrix4x4 PredictDrawWorld()
    {
        var anchor = this;
        while (anchor != null && !anchor.IsFollowing)
            anchor = anchor.parent;

        if (anchor == null || !anchor.TryReadFollowed(out var read) || !read.Present)
            return ResolveDrawWorld();

        lock (Scene3D.GraphLock)
        {
            var parentWorld = Matrix4x4.Identity;
            var toParent = Matrix4x4.Identity;
            var parentRotation = Quaternion.Identity;
            if (anchor.parent != null)
            {
                parentWorld = anchor.parent.ResolveWorld();
                if (!Matrix4x4.Invert(parentWorld, out toParent) || !Matrix4x4.Decompose(parentWorld, out _, out parentRotation, out _))
                {
                    toParent = Matrix4x4.Identity;
                    parentRotation = Quaternion.Identity;
                    parentWorld = Matrix4x4.Identity;
                }
            }

            FollowMath.Place(anchor.followOptions, read.Position, read.Rotation, out var worldPosition, out var worldRotation);
            var position = Vector3.Transform(worldPosition, toParent);
            var rotation = Quaternion.Normalize(Quaternion.Inverse(parentRotation) * worldRotation);
            var world = anchor.ConstrainedWorld(
                Matrix4x4.CreateScale(anchor.localScale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position) * parentWorld);

            PredictChain.Clear();
            for (var node = this; node != anchor; node = node.parent!)
                PredictChain.Add(node);

            for (var i = PredictChain.Count - 1; i >= 0; i--)
            {
                var node = PredictChain[i];
                var local = Matrix4x4.CreateScale(node.localScale)
                            * Matrix4x4.CreateFromQuaternion(node.localRotation)
                            * Matrix4x4.CreateTranslation(node.localPosition);
                world = node.ConstrainedWorld(local * world);
            }

            PredictChain.Clear();

            if (FacingActive)
                return Matrix4x4.CreateScale(FacingScale) * Matrix4x4.CreateFromQuaternion(FacingRotation) * Matrix4x4.CreateTranslation(world.Translation);

            return FacingScale == 1f ? world : Matrix4x4.CreateScale(FacingScale) * world;
        }
    }

    // Game thread, at Present: the pose of the frame the render thread is about to draw.
    internal void SampleFollow()
    {
        if (!TryReadFollowed(out var read))
            return;

        lock (followSync)
        {
            followPending = read;
            followPendingValid = true;
        }
    }

    // Render thread. Places from the sample taken for this frame, if there is one.
    internal void PlaceSampledFollow()
    {
        FollowRead read;
        lock (followSync)
        {
            if (!followPendingValid)
                return;

            read = followPending;
            followPendingValid = false;
        }

        Place(in read);
    }

    private bool TryReadFollowed(out FollowRead read)
    {
        read = default;
        if (FollowTarget is not { } resolve)
            return false;

        var target = resolve();
        if (target == null || target.Address == nint.Zero)
            return true;

        if (!BoneHelper.TryGetWorldTransform(target, followOptions.Bone, out read.Position, out read.Rotation))
        {
            read.Position = target.Position;
            read.Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, target.Rotation);
        }

        read.Present = true;
        return true;
    }

    private void Place(in FollowRead read)
    {
        if (!read.Present)
        {
            if (followOptions.HideWhenAbsent && Visible)
            {
                FollowHid = true;
                Visible = false;
            }

            followPlaced = false;
            return;
        }

        if (FollowHid)
        {
            FollowHid = false;
            Visible = true;
        }

        var framePosition = read.Position;
        var frameRotation = read.Rotation;

        lock (Scene3D.GraphLock)
        {
            if (Destroyed)
                return;

            var toParent = Matrix4x4.Identity;
            var parentRotation = Quaternion.Identity;
            var parentWorld = Matrix4x4.Identity;
            if (parent != null)
            {
                parentWorld = parent.ResolveWorld();
                if (!Matrix4x4.Invert(parentWorld, out toParent) || !Matrix4x4.Decompose(parentWorld, out _, out parentRotation, out _))
                {
                    toParent = Matrix4x4.Identity;
                    parentRotation = Quaternion.Identity;
                    parentWorld = Matrix4x4.Identity;
                }
            }

            // Moved since it was placed: what the hand did becomes the offset, in the frame it was done in.
            if (followPlaced && (localPosition != followWrittenPosition || localRotation != followWrittenRotation))
            {
                var movedPosition = Vector3.Transform(localPosition, parentWorld);
                var movedRotation = Quaternion.Normalize(parentRotation * localRotation);
                followOptions = FollowMath.Absorb(followOptions, followFramePosition, followFrameRotation, movedPosition, movedRotation);
            }

            FollowMath.Place(followOptions, framePosition, frameRotation, out var worldPosition, out var worldRotation);
            var position = Vector3.Transform(worldPosition, toParent);
            var rotation = Quaternion.Normalize(Quaternion.Inverse(parentRotation) * worldRotation);

            followFramePosition = framePosition;
            followFrameRotation = frameRotation;
            followWrittenPosition = position;
            followWrittenRotation = rotation;
            followPlaced = true;

            if (localPosition == position && localRotation == rotation)
                return;

            localPosition = position;
            localRotation = rotation;
            InvalidateGroupBounds(includeSelf: false);
            MarkDirty();
        }
    }
}
