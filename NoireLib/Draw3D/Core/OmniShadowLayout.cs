using System;
using System.Numerics;
using TerraFX.Interop.DirectX;

namespace NoireLib.Draw3D.Core;

// How the game lays out a point light's shadow, learnt from its own shadow mask draw: four faces, each a perspective
// frustum around an axis, and the face a direction falls in told by the game's index table, a cube texture holding the
// face number as g + 2b + 3a (the shader reads it through a yzw swizzle). Draw3D's shadowed lights keep that table and the game's face size, so the game's mask
// shader reads their maps as it reads its own. The faces sit two by two in one depth atlas. The shader maps a position
// straight into the atlas, clamps it to the face's rectangle and compares its depth there.
internal sealed class OmniShadowLayout
{
    public const int Faces = 4;

    // An entry of the table that names no face.
    public const byte NoFace = 255;

    // A frustum reaches this far past the directions the table gives its face, as a fraction of its width: a receiver's
    // normal offset and the filter's taps stay on stored depth.
    private const float Margin = 0.04f;

    // A table direction this close to square with its face's axis (cosine) cannot be held by one frustum.
    private const float MinAxisCosine = 0.05f;

    private const int MinFaceSize = 64;
    private const int MaxFaceSize = 2048;

    private readonly Vector3[] axis = new Vector3[Faces];
    private readonly Vector3[] right = new Vector3[Faces];
    private readonly Vector3[] up = new Vector3[Faces];

    // Each frustum's tangent extents: x min, x max, y min, y max.
    private readonly Vector4[] extent = new Vector4[Faces];

    private OmniShadowLayout(int faceSize, bool reversedDepth)
    {
        FaceSize = faceSize;
        ReversedDepth = reversedDepth;
    }

    public int FaceSize { get; }

    public int AtlasSize => FaceSize * 2;

    // Depth falling with distance, for a game that compares with GREATER.
    public bool ReversedDepth { get; }

    // What an empty map holds: the far plane.
    public float ClearDepth => ReversedDepth ? 0f : 1f;

    public Vector3 Axis(int face) => axis[face];

    // The face a table texel names from its green, blue and alpha: g + 2b + 3a, truncated as the shader truncates it.
    public static byte FaceOf(float g, float b, float a)
    {
        var face = (int)(g + (2f * b) + (3f * a) + 0.1f);
        return face is >= 0 and < Faces ? (byte)face : NoFace;
    }

    // A cube texel's direction, Direct3D face order (+X, -X, +Y, -Y, +Z, -Z), u and v from 0 to 1 across the face.
    public static Vector3 CubeDirection(int face, float u, float v)
    {
        var s = (2f * u) - 1f;
        var t = (2f * v) - 1f;
        var direction = face switch
        {
            0 => new Vector3(1f, -t, -s),
            1 => new Vector3(-1f, -t, s),
            2 => new Vector3(s, 1f, t),
            3 => new Vector3(s, -1f, -t),
            4 => new Vector3(s, -t, 1f),
            _ => new Vector3(-s, -t, -1f),
        };
        return Vector3.Normalize(direction);
    }

    // The face size a rectangle of the game's g_OmniShadowParam spans on its map (x, y min, then x, y max, in 0 to 1),
    // to the power of two, or 0 when the rectangle is empty.
    public static int FaceSizeOf(Vector4 rectangle, uint width, uint height)
    {
        var texels = MathF.Max((rectangle.Z - rectangle.X) * width, (rectangle.W - rectangle.Y) * height);
        if (texels < 1f)
            return 0;

        var size = MinFaceSize;
        while (size < texels - 1f && size < MaxFaceSize)
            size *= 2;

        return size;
    }

    // From the face each texel of the table names, its six faces in Direct3D order, row by row.
    public static OmniShadowLayout? FromIndexTable(ReadOnlySpan<byte> faces, int width, int height, int faceSize, bool reversedDepth, out string failure)
    {
        failure = string.Empty;
        if (width <= 0 || height <= 0 || faces.Length < 6 * width * height)
        {
            failure = "the index table is empty";
            return null;
        }

        var layout = new OmniShadowLayout(Math.Clamp(faceSize, MinFaceSize, MaxFaceSize), reversedDepth);
        var sums = new Vector3[Faces];
        for (var cube = 0; cube < 6; cube++)
        {
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var face = faces[((cube * height) + y) * width + x];
                    if (face == NoFace)
                    {
                        failure = "the index table names a face past the fourth";
                        return null;
                    }

                    sums[face] += CubeDirection(cube, (x + 0.5f) / width, (y + 0.5f) / height);
                }
            }
        }

        for (var face = 0; face < Faces; face++)
        {
            if (sums[face].LengthSquared() < 1e-12f)
            {
                failure = $"face {face} holds no direction";
                return null;
            }

            var a = Vector3.Normalize(sums[face]);
            var reference = MathF.Abs(a.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            var r = Vector3.Normalize(Vector3.Cross(reference, a));
            layout.axis[face] = a;
            layout.right[face] = r;
            layout.up[face] = Vector3.Cross(a, r);
            layout.extent[face] = new Vector4(float.MaxValue, float.MinValue, float.MaxValue, float.MinValue);
        }

        for (var cube = 0; cube < 6; cube++)
        {
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var face = faces[((cube * height) + y) * width + x];
                    var direction = CubeDirection(cube, (x + 0.5f) / width, (y + 0.5f) / height);
                    var along = Vector3.Dot(direction, layout.axis[face]);
                    if (along < MinAxisCosine)
                    {
                        failure = $"face {face} spans more than one frustum holds";
                        return null;
                    }

                    var tx = Vector3.Dot(direction, layout.right[face]) / along;
                    var ty = Vector3.Dot(direction, layout.up[face]) / along;
                    ref var e = ref layout.extent[face];
                    e = new Vector4(MathF.Min(e.X, tx), MathF.Max(e.Y, tx), MathF.Min(e.Z, ty), MathF.Max(e.W, ty));
                }
            }
        }

        for (var face = 0; face < Faces; face++)
        {
            ref var e = ref layout.extent[face];
            var wx = (e.Y - e.X) * Margin;
            var wy = (e.W - e.Z) * Margin;
            e = new Vector4(e.X - wx, e.Y + wx, e.Z - wy, e.W + wy);
        }

        return layout;
    }

    // How much of the table the game's own lamp agrees with: the share of table directions that the lamp's face matrices
    // (g_OmniShadowParam, first map) take inside the rectangle of the face the table names. The lamp's light space is
    // its g_LightParam m_WorldViewInversMatrix (view to light, three rows at float 52) around m_Position (float 0, view
    // space). Near 1 when the table is read as the game's shader reads it.
    public static float AgreementWithLamp(ReadOnlySpan<byte> faces, int width, int height, ReadOnlySpan<float> omni, ReadOnlySpan<float> lightParam)
    {
        if (width <= 0 || height <= 0 || faces.Length < 6 * width * height || omni.Length < 84 || lightParam.Length < 64)
            return 0f;

        var viewToLight = new Matrix4x4(
            lightParam[52], lightParam[56], lightParam[60], 0f,
            lightParam[53], lightParam[57], lightParam[61], 0f,
            lightParam[54], lightParam[58], lightParam[62], 0f,
            lightParam[55], lightParam[59], lightParam[63], 1f);
        if (!Matrix4x4.Invert(viewToLight, out var lightToView))
            return 0f;

        var lamp = Vector3.Transform(new Vector3(lightParam[0], lightParam[1], lightParam[2]), viewToLight);
        var held = 0;
        var tried = 0;
        for (var cube = 0; cube < 6; cube++)
        {
            for (var y = 0; y < height; y++)
            {
                for (var x = 0; x < width; x++)
                {
                    var face = faces[((cube * height) + y) * width + x];
                    if (face == NoFace)
                        continue;

                    tried++;
                    var point = Vector3.Transform(lamp + CubeDirection(cube, (x + 0.5f) / width, (y + 0.5f) / height), lightToView);
                    var at = face * 16;
                    var w = Row(omni, at + 12, point);
                    if (w <= 0f)
                        continue;

                    var u = Row(omni, at, point) / w;
                    var v = Row(omni, at + 4, point) / w;
                    var rect = 68 + (face * 4);
                    const float slack = 1e-3f;
                    if (u >= omni[rect] - slack && u <= omni[rect + 2] + slack && v >= omni[rect + 1] - slack && v <= omni[rect + 3] + slack)
                        held++;
                }
            }
        }

        return tried == 0 ? 0f : (float)held / tried;

        static float Row(ReadOnlySpan<float> m, int at, Vector3 p) => (m[at] * p.X) + (m[at + 1] * p.Y) + (m[at + 2] * p.Z) + m[at + 3];
    }

    // A face's frustum around a light, for row vectors relative to the light's position: clip space, depth 0 to 1 from
    // near to far (1 to 0 when reversed).
    public Matrix4x4 LightToClip(int face, float near, float far)
    {
        var a = axis[face];
        var e = extent[face];
        var cx = (right[face] * (2f / (e.Y - e.X))) - (a * ((e.X + e.Y) / (e.Y - e.X)));
        var cy = (up[face] * (2f / (e.W - e.Z))) - (a * ((e.Z + e.W) / (e.W - e.Z)));
        float scale, offset;
        if (ReversedDepth)
        {
            scale = -near / (far - near);
            offset = near * far / (far - near);
        }
        else
        {
            scale = far / (far - near);
            offset = -near * far / (far - near);
        }

        var cz = a * scale;
        return new Matrix4x4(
            cx.X, cy.X, cz.X, a.X,
            cx.Y, cy.Y, cz.Y, a.Y,
            cx.Z, cy.Z, cz.Z, a.Z,
            0f, 0f, offset, 0f);
    }

    // From a face's clip space to the atlas: u and v over w, its depth kept.
    public static Matrix4x4 ClipToAtlas(int face)
    {
        var u = (face % 2) * 0.5f;
        var v = (face / 2) * 0.5f;
        return new Matrix4x4(
            0.25f, 0f, 0f, 0f,
            0f, -0.25f, 0f, 0f,
            0f, 0f, 1f, 0f,
            u + 0.25f, v + 0.25f, 0f, 1f);
    }

    // The face's rectangle in the atlas, half a texel in from its edges: x, y min, then x, y max.
    public Vector4 AtlasRectangle(int face)
    {
        float size = AtlasSize;
        var (x, y) = CellOrigin(face);
        return new Vector4((x + 0.5f) / size, (y + 0.5f) / size, (x + FaceSize - 0.5f) / size, (y + FaceSize - 0.5f) / size);
    }

    // The face's cell in the atlas, in texels from its top left.
    public (int X, int Y) CellOrigin(int face) => ((face % 2) * FaceSize, (face / 2) * FaceSize);

    public D3D11_VIEWPORT Viewport(int face) => new()
    {
        TopLeftX = CellOrigin(face).X,
        TopLeftY = CellOrigin(face).Y,
        Width = FaceSize,
        Height = FaceSize,
        MaxDepth = 1f,
    };

    public string Describe()
    {
        var parts = new string[Faces];
        for (var face = 0; face < Faces; face++)
        {
            var a = axis[face];
            var e = extent[face];
            var degrees = (MathF.Atan(e.Y) - MathF.Atan(e.X)) * 180f / MathF.PI;
            parts[face] = $"({a.X:F2} {a.Y:F2} {a.Z:F2}) {degrees:F0} deg wide";
        }

        return $"{Faces} faces of {FaceSize} px{(ReversedDepth ? ", reversed depth" : string.Empty)}: {string.Join(", ", parts)}";
    }
}
