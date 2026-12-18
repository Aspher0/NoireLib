using System;
using System.Numerics;

namespace NoireLib.Helpers;

internal readonly record struct SurfaceVector(double X, double Y, double Z)
{
    internal double this[int axis] => axis == 0 ? X : axis == 1 ? Y : Z;
    internal double Length => Math.Sqrt(Dot(this, this));
    internal bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);
    internal Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);
    public static implicit operator SurfaceVector(Vector3 v) => new(v.X, v.Y, v.Z);
    public static SurfaceVector operator +(SurfaceVector a, SurfaceVector b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static SurfaceVector operator -(SurfaceVector a, SurfaceVector b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static SurfaceVector operator *(SurfaceVector a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public static SurfaceVector operator /(SurfaceVector a, double s) => new(a.X / s, a.Y / s, a.Z / s);
    internal static double Dot(SurfaceVector a, SurfaceVector b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    internal static SurfaceVector Cross(SurfaceVector a, SurfaceVector b)
        => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
}
