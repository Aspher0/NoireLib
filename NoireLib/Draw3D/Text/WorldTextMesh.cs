using NoireLib.Draw3D.Geometry;
using NoireLib.UI;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireLib.Draw3D.Text;

// Turns laid-out glyphs into quads in the text's own plane: X to the right, Y up, one line one unit high,
// the first line's top at Y = 0 before alignment. Shadow, outline and fill are laid in that order, so the
// triangles drawn in index order stack the way they should.
internal static class WorldTextMesh
{
    // The eight directions the outline is stamped in.
    private static readonly Vector2[] Ring =
    [
        new(1f, 0f), new(-1f, 0f), new(0f, 1f), new(0f, -1f),
        new(0.7071f, 0.7071f), new(-0.7071f, 0.7071f), new(0.7071f, -0.7071f), new(-0.7071f, -0.7071f),
    ];

    public static int QuadsPerGlyph(WorldTextStyle style)
        => 1 + (HasOutline(style) ? Ring.Length : 0) + (style.ShadowColor.W > 0f ? 1 : 0);

    private static bool HasOutline(WorldTextStyle style) => style.OutlineColor.W > 0f && style.OutlineWidth > 0f;

    // The quads of one atlas page. Colors are per vertex: the material's own color stays white.
    public static void Build(GlyphLayout layout, int page, WorldTextStyle style, List<Vertex3D> vertices, List<uint> indices)
    {
        if (layout.LineHeight <= 0f)
            return;

        var unit = 1f / layout.LineHeight;
        var spacing = style.LineSpacing <= 0f ? 1f : style.LineSpacing;
        var lines = layout.LineWidths.Count;

        // Centred vertically on the position, whatever the number of lines.
        var blockHeight = 1f + ((lines - 1) * spacing);
        var top = blockHeight * 0.5f;

        if (style.ShadowColor.W > 0f)
            Layer(layout, page, style, unit, spacing, top, style.ShadowOffset, style.ShadowColor, tintColored: true, vertices, indices);

        if (HasOutline(style))
        {
            foreach (var direction in Ring)
                Layer(layout, page, style, unit, spacing, top, direction * style.OutlineWidth, style.OutlineColor, tintColored: true, vertices, indices);
        }

        Layer(layout, page, style, unit, spacing, top, Vector2.Zero, style.Color, tintColored: false, vertices, indices);
    }

    // offset is in line heights, X to the right and Y down.
    private static void Layer(GlyphLayout layout, int page, WorldTextStyle style, float unit, float spacing, float top, Vector2 offset, Vector4 color,
        bool tintColored, List<Vertex3D> vertices, List<uint> indices)
    {
        foreach (var glyph in layout.Glyphs)
        {
            if (glyph.Page != page)
                continue;

            var width = layout.LineWidths[glyph.Line] * unit;
            var left = style.Align switch
            {
                TextAlign.Left => 0f,
                TextAlign.Right => -width,
                _ => -width * 0.5f,
            };

            // The layout stacks lines one line height apart. The spacing stretches that.
            var lineTop = glyph.Line * layout.LineHeight;
            var down = (glyph.Line * spacing) + offset.Y;
            var x0 = left + (glyph.X0 * unit) + offset.X;
            var x1 = left + (glyph.X1 * unit) + offset.X;
            var y0 = top - (((glyph.Y0 - lineTop) * unit) + down);
            var y1 = top - (((glyph.Y1 - lineTop) * unit) + down);

            // A glyph with its own colors keeps them in the fill and only takes the alpha.
            var tint = glyph.Colored && !tintColored ? new Vector4(1f, 1f, 1f, color.W) : color;

            var first = (uint)vertices.Count;
            vertices.Add(new Vertex3D(new Vector3(x0, y0, 0f), Vector3.UnitZ, glyph.Uv0, tint));
            vertices.Add(new Vertex3D(new Vector3(x1, y0, 0f), Vector3.UnitZ, new Vector2(glyph.Uv1.X, glyph.Uv0.Y), tint));
            vertices.Add(new Vertex3D(new Vector3(x1, y1, 0f), Vector3.UnitZ, glyph.Uv1, tint));
            vertices.Add(new Vertex3D(new Vector3(x0, y1, 0f), Vector3.UnitZ, new Vector2(glyph.Uv0.X, glyph.Uv1.Y), tint));

            indices.Add(first);
            indices.Add(first + 1);
            indices.Add(first + 2);
            indices.Add(first);
            indices.Add(first + 2);
            indices.Add(first + 3);
        }
    }

    // The rotation turning the text's own plane to the camera. right and up are where the screen's right and up
    // point in the world at the text's position.
    public static Quaternion Facing(TextFacing facing, Vector3 right, Vector3 up)
    {
        if (facing == TextFacing.CameraUpright)
        {
            up = Vector3.UnitY;
            right -= up * Vector3.Dot(right, up);
            if (right.LengthSquared() < 1e-8f)
                return Quaternion.Identity;
        }

        right = Vector3.Normalize(right);
        up = Vector3.Normalize(up - (right * Vector3.Dot(up, right)));
        var normal = Vector3.Cross(right, up);

        var basis = new Matrix4x4(
            right.X, right.Y, right.Z, 0f,
            up.X, up.Y, up.Z, 0f,
            normal.X, normal.Y, normal.Z, 0f,
            0f, 0f, 0f, 1f);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(basis));
    }

    // Opacity and scale of a fly text at an age, and how far it has travelled.
    public static void Fly(FlyTextOptions options, float age, out Vector3 travelled, out float opacity, out float scale)
    {
        var duration = MathF.Max(options.Duration, 1e-3f);
        age = Math.Clamp(age, 0f, duration);

        travelled = (options.Velocity * age) + (options.Gravity * (0.5f * age * age));

        var appear = options.FadeIn > 0f ? Math.Clamp(age / options.FadeIn, 0f, 1f) : 1f;
        var vanish = options.FadeOut > 0f ? Math.Clamp((duration - age) / options.FadeOut, 0f, 1f) : 1f;
        opacity = MathF.Min(appear, vanish);

        var settle = options.PopDuration > 0f ? Math.Clamp(age / options.PopDuration, 0f, 1f) : 1f;
        scale = options.PopScale + ((1f - options.PopScale) * (1f - ((1f - settle) * (1f - settle))));
    }
}
