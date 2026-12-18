using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using System;
using System.Numerics;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace NoireLib.Helpers;

/// <summary>Reads where a game object's bones stand in the world.</summary>
public static unsafe class BoneHelper
{
    /// <summary>The root of every character skeleton.</summary>
    public const string Root = "n_root";

    /// <summary>
    /// Reads a bone's world position and rotation from the pose the object holds, as the game does when it attaches
    /// an effect to the bone. Framework thread only, once <see cref="CharacterHelper.IsStateReady"/>.
    /// </summary>
    /// <param name="gameObject">The object to read.</param>
    /// <param name="boneName">The bone's name in the skeleton, such as <c>j_kao</c> for the head.</param>
    /// <param name="position">The bone's world position.</param>
    /// <param name="rotation">The bone's world rotation.</param>
    /// <returns>False when the object has no drawn skeleton or no bone of that name.</returns>
    public static bool TryGetWorldTransform(IGameObject gameObject, string boneName, out Vector3 position, out Quaternion rotation)
    {
        position = default;
        rotation = Quaternion.Identity;
        if (gameObject == null || string.IsNullOrEmpty(boneName) || gameObject.Address == nint.Zero || !CharacterHelper.IsStateReady)
            return false;

        var obj = (GameObjectStruct*)gameObject.Address;
        var draw = obj->DrawObject;
        if (draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase)
            return false;

        var skeleton = ((CharacterBase*)draw)->Skeleton;
        if (skeleton == null || skeleton->PartialSkeletons == null)
            return false;

        for (var p = 0; p < skeleton->PartialSkeletonCount; p++)
        {
            var pose = skeleton->PartialSkeletons[p].GetHavokPose(0);
            if (pose == null || pose->Skeleton == null)
                continue;

            var bones = pose->Skeleton->Bones;
            var count = Math.Min(bones.Length, pose->ModelPose.Length);
            for (var i = 0; i < count; i++)
            {
                if (!string.Equals(bones[i].Name.String, boneName, StringComparison.Ordinal))
                    continue;

                if (!TryModelSpace(pose, i, 0, out var model))
                    return false;

                var root = skeleton->Transform;
                var rootRotation = new Quaternion(root.Rotation.X, root.Rotation.Y, root.Rotation.Z, root.Rotation.W);
                var rootScale = new Vector3(root.Scale.X, root.Scale.Y, root.Scale.Z);
                var local = new Vector3(model.Translation.X, model.Translation.Y, model.Translation.Z) * rootScale;

                position = new Vector3(root.Position.X, root.Position.Y, root.Position.Z) + Vector3.Transform(local, rootRotation);
                rotation = Quaternion.Normalize(rootRotation * new Quaternion(model.Rotation.X, model.Rotation.Y, model.Rotation.Z, model.Rotation.W));
                return true;
            }
        }

        return false;
    }

    // Havok's F_BONE_MODEL_DIRTY. A bone the physics moved has its local transform written and its model-space one
    // left stale with this bit set; the game recomputes it from the parents when it attaches something to the bone.
    private const uint ModelDirty = 2;

    private const int MaxDepth = 256;

    // The bone in model space as the game reads it, without writing the pose back.
    private static bool TryModelSpace(hkaPose* pose, int bone, int depth, out hkQsTransformf model)
    {
        model = default;
        if ((uint)bone >= (uint)pose->ModelPose.Length || depth > MaxDepth)
            return false;

        var flags = pose->BoneFlags;
        if (bone >= flags.Length || (flags[bone] & ModelDirty) == 0)
        {
            model = pose->ModelPose[bone];
            return true;
        }

        if (bone >= pose->LocalPose.Length || bone >= pose->Skeleton->ParentIndices.Length)
            return false;

        var local = pose->LocalPose[bone];
        int parent = pose->Skeleton->ParentIndices[bone];
        if (parent < 0)
        {
            model = local;
            return true;
        }

        if (!TryModelSpace(pose, parent, depth + 1, out var parentModel))
            return false;

        model = Multiply(in parentModel, in local);
        return true;
    }

    // hkQsTransform product: scale, rotate and move the child by the parent.
    private static hkQsTransformf Multiply(in hkQsTransformf a, in hkQsTransformf b)
    {
        var aRotation = new Quaternion(a.Rotation.X, a.Rotation.Y, a.Rotation.Z, a.Rotation.W);
        var aScale = new Vector3(a.Scale.X, a.Scale.Y, a.Scale.Z);
        var translation = new Vector3(a.Translation.X, a.Translation.Y, a.Translation.Z)
            + Vector3.Transform(new Vector3(b.Translation.X, b.Translation.Y, b.Translation.Z) * aScale, aRotation);
        var rotation = Quaternion.Normalize(aRotation * new Quaternion(b.Rotation.X, b.Rotation.Y, b.Rotation.Z, b.Rotation.W));
        var scale = aScale * new Vector3(b.Scale.X, b.Scale.Y, b.Scale.Z);

        hkQsTransformf result = default;
        result.Translation.X = translation.X;
        result.Translation.Y = translation.Y;
        result.Translation.Z = translation.Z;
        result.Rotation.X = rotation.X;
        result.Rotation.Y = rotation.Y;
        result.Rotation.Z = rotation.Z;
        result.Rotation.W = rotation.W;
        result.Scale.X = scale.X;
        result.Scale.Y = scale.Y;
        result.Scale.Z = scale.Z;
        return result;
    }
}
