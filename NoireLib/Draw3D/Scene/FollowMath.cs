using System.Numerics;

namespace NoireLib.Draw3D.Scene;

// Where a following node stands for a followed frame, and the offset that puts it where a hand left it.
internal static class FollowMath
{
    public static void Place(FollowOptions options, Vector3 framePosition, Quaternion frameRotation, out Vector3 position, out Quaternion rotation)
    {
        if (options.FollowRotation)
        {
            position = framePosition + Vector3.Transform(options.Offset, frameRotation);
            rotation = Quaternion.Normalize(frameRotation * options.Rotation);
            return;
        }

        position = framePosition + options.Offset;
        rotation = options.Rotation;
    }

    // The inverse of Place: the options under which the node stands at position and rotation.
    public static FollowOptions Absorb(FollowOptions options, Vector3 framePosition, Quaternion frameRotation, Vector3 position, Quaternion rotation)
    {
        if (!options.FollowRotation)
            return options with { Offset = position - framePosition, Rotation = Quaternion.Normalize(rotation) };

        var toFrame = Quaternion.Inverse(frameRotation);
        return options with
        {
            Offset = Vector3.Transform(position - framePosition, toFrame),
            Rotation = Quaternion.Normalize(toFrame * rotation),
        };
    }
}
