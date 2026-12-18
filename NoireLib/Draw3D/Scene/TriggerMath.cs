using System;
using System.Numerics;

namespace NoireLib.Draw3D.Scene;

internal static class TriggerMath
{
    // box maps the unit cube centred on the origin onto the volume. The body is the upright segment from the feet,
    // widened by radius. A widened body is tested against the box grown by that radius on every side, which is
    // generous by at most the radius at the box's corners.
    public static bool BodyInsideBox(in Matrix4x4 box, Vector3 feet, float height, float radius)
    {
        if (!Matrix4x4.Invert(box, out var toBox))
            return false;

        var a = Vector3.Transform(feet, toBox);
        var b = Vector3.Transform(feet + new Vector3(0f, height, 0f), toBox);

        var half = new Vector3(
            0.5f + Grow(new Vector3(box.M11, box.M12, box.M13), radius),
            0.5f + Grow(new Vector3(box.M21, box.M22, box.M23), radius),
            0.5f + Grow(new Vector3(box.M31, box.M32, box.M33), radius));

        // Slab test of the segment a + t (b - a), t in 0..1.
        var d = b - a;
        float t0 = 0f, t1 = 1f;
        return Clip(a.X, d.X, half.X, ref t0, ref t1)
            && Clip(a.Y, d.Y, half.Y, ref t0, ref t1)
            && Clip(a.Z, d.Z, half.Z, ref t0, ref t1);
    }

    // The margin in box units along an axis whose world length is the axis vector's.
    private static float Grow(Vector3 axis, float margin)
    {
        var length = axis.Length();
        return margin > 0f && length > 1e-6f ? margin / length : 0f;
    }

    private static bool Clip(float origin, float direction, float half, ref float t0, ref float t1)
    {
        if (MathF.Abs(direction) < 1e-9f)
            return MathF.Abs(origin) <= half;

        var near = (-half - origin) / direction;
        var far = (half - origin) / direction;
        if (near > far)
            (near, far) = (far, near);

        t0 = MathF.Max(t0, near);
        t1 = MathF.Min(t1, far);
        return t0 <= t1;
    }

    // Grows the volume by a margin on every side, whatever its scale.
    public static Matrix4x4 Pad(in Matrix4x4 box, float margin)
        => margin > 0f ? Core.OcclusionCuller.Inflate(in box, margin) : box;

    // The twelve edges of the unit cube, as corner index pairs. Corner i has bit 0 on X, bit 1 on Y, bit 2 on Z.
    public static ReadOnlySpan<byte> Edges => [0, 1, 2, 3, 4, 5, 6, 7, 0, 2, 1, 3, 4, 6, 5, 7, 0, 4, 1, 5, 2, 6, 3, 7];

    public static Vector3 Corner(in Matrix4x4 box, int index)
        => Vector3.Transform(new Vector3((index & 1) != 0 ? 0.5f : -0.5f, (index & 2) != 0 ? 0.5f : -0.5f, (index & 4) != 0 ? 0.5f : -0.5f), box);
}
