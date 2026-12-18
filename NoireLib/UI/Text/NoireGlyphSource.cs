using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ManagedFontAtlas;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace NoireLib.UI;

// One glyph of a laid-out text, in the font's own pixels: x to the right, y down from the top of the first line.
internal struct LaidGlyph
{
    public float X0;
    public float Y0;
    public float X1;
    public float Y1;
    public Vector2 Uv0;
    public Vector2 Uv1;
    public int Page;      // into GlyphLayout.Pages
    public int Line;
    public bool Colored;  // carries its own color, as an emoji does
}

internal sealed class GlyphLayout
{
    public readonly List<LaidGlyph> Glyphs = new();
    public readonly List<nint> Pages = new();        // the atlas textures the glyphs sit in, as D3D11 shader resource views
    public readonly List<float> LineWidths = new();
    public float LineHeight;
    public nint Identity;                            // changes when the font is rebuilt

    public void Clear()
    {
        Glyphs.Clear();
        Pages.Clear();
        LineWidths.Clear();
        LineHeight = 0f;
        Identity = 0;
    }
}

// Where a text's glyphs come from: a face built at the ladder sizes, or null for the host's font as it is.
internal readonly record struct GlyphSource(NoireFont? Face);

// Glyphs and atlas textures for text drawn outside ImGui. Draw thread only.
internal static unsafe class NoireGlyphSource
{
    // The sizes a face is built at. A text takes the first one at least as tall as it stands on screen, so a glyph is
    // never stretched up. Above the last it is.
    public static readonly float[] Steps = [16f, 24f, 32f, 48f, 64f, 96f, 128f];

    // The font Dalamud ships as its default, built through NoireFont so the sizes are cached on disk.
    private const string SharpAssetPath = "UIRes/NotoSansCJKjp-Medium.otf";

    private const string DisposeKey = "NoireLib.UI.NoireGlyphSource";
    private const string ScriptKey = "NoireLib.UI.NoireGlyphSource";

    private static readonly HashSet<NoireFont> Requested = new();
    private static readonly SortedSet<char> Scripts = new();

    private static NoireFont? sharpFace;
    private static bool sharpFaceMissing;

    // The host's interface font as it is.
    public static IFontHandle? Handle()
        => NoireService.IsInitialized() ? NoireService.PluginInterface.UiBuilder.DefaultFontHandle : null;

    // Dalamud's own face, or null when its file is not where Dalamud keeps it.
    public static NoireFont? SharpFace
    {
        get
        {
            if (sharpFace != null || sharpFaceMissing || !NoireService.IsInitialized())
                return sharpFace;

            var path = System.IO.Path.Combine(NoireService.PluginInterface.DalamudAssetDirectory.FullName, SharpAssetPath);
            if (!System.IO.File.Exists(path))
            {
                sharpFaceMissing = true;
                NoireLogger.LogWarning($"Dalamud's default font was not found at {path}. Sharp world text draws with the interface font.", "[Draw3D] ");
                return null;
            }

            sharpFace = NoireFont.FromFile(path);
            if (!NoireLibMain.IsRegisteredOnDispose(DisposeKey))
                NoireLibMain.RegisterOnDispose(DisposeKey, Cleanup);

            return sharpFace;
        }
    }

    // Builds every step of a face in the background. A later session loads them from disk.
    public static void Request(NoireFont face)
    {
        if (Requested.Add(face))
            face.Request(Steps);
    }

    // Starts the build of Dalamud's face, so the first text asking for it finds it built.
    public static void Prewarm()
    {
        if (SharpFace is { } face)
            Request(face);
    }

    // The step a text standing screenPx tall takes. The one it has is kept while it still covers the text and is not
    // more than a step too large, so a text hovering around a boundary does not rebuild every frame.
    public static float StepFor(float screenPx, float current)
    {
        if (current > 0f && screenPx <= current && screenPx > current * 0.6f)
            return current;

        foreach (var step in Steps)
        {
            if (step >= screenPx)
                return step;
        }

        return Steps[^1];
    }

    // Glyphs the fonts lack until a text asks for them. The set only grows, so a text that comes and goes builds once.
    public static void Include(ReadOnlySpan<char> text)
    {
        var grew = false;
        foreach (var c in text)
        {
            if (NoireScriptFonts.IsCjk(c))
                grew |= Scripts.Add(c);
        }

        if (grew)
            NoireScriptFonts.Include(ScriptKey, [new string([.. Scripts])]);
    }

    // The face at the step, or at the nearest built step while that one builds. Nothing while none is built: a text
    // waits for its face rather than draw soft.
    private static bool TryOpen(in GlyphSource source, float stepPx, out ImFontPtr font, out ILockedImFont? locked)
    {
        locked = null;
        font = default;

        if (source.Face is { } face)
        {
            Request(face);
            var built = NearestBuilt(face, stepPx);
            if (built <= 0f)
                return false;

            font = face.Font(built);
            return !font.IsNull;
        }

        if (Handle() is not { Available: true } host)
            return false;

        locked = host.Lock();
        font = locked.ImFont;
        return true;
    }

    // Prefers a larger built step over a smaller one: downscaled glyphs stay sharp, upscaled ones do not.
    private static float NearestBuilt(NoireFont face, float stepPx)
    {
        var above = 0f;
        var below = 0f;
        foreach (var step in Steps)
        {
            if (!face.IsReady(step))
                continue;

            if (step >= stepPx)
            {
                if (above <= 0f)
                    above = step;
            }
            else
            {
                below = step;
            }
        }

        return above > 0f ? above : below;
    }

    // 0 while no font is built. Anything laid out under another identity is stale.
    public static nint Identity(in GlyphSource source, float stepPx)
    {
        if (!NoireService.IsInitialized() || !TryOpen(in source, stepPx, out var font, out var locked))
            return 0;

        using (locked)
            return IdentityOf(font);
    }

    private static nint IdentityOf(ImFontPtr font)
    {
        if (font.IsNull)
            return 0;

        var atlas = font.Handle->ContainerAtlas;
        if (atlas == null || atlas->Textures.Size == 0)
            return 0;

        return (nint)font.Handle ^ ((nint)atlas->Textures.Data[0].TexID.Handle * 31);
    }

    // False while the font is not built. Lines break on '\n'. A character the font lacks takes its fallback glyph.
    public static bool TryLayout(in GlyphSource source, float stepPx, ReadOnlySpan<char> text, GlyphLayout into)
    {
        into.Clear();
        if (!NoireService.IsInitialized() || !TryOpen(in source, stepPx, out var font, out var opened))
            return false;

        using var locked = opened;
        if (font.IsNull || font.FontSize <= 0f)
            return false;

        var native = font.Handle;
        var atlas = native->ContainerAtlas;
        if (atlas == null)
            return false;

        into.LineHeight = native->FontSize;
        into.Identity = IdentityOf(font);

        var kerning = native->KerningPairs.Size > 0;
        var x = 0f;
        var line = 0;
        ushort previous = 0;

        foreach (var c in text)
        {
            if (c == '\n')
            {
                into.LineWidths.Add(x);
                x = 0f;
                line++;
                previous = 0;
                continue;
            }

            if (c < 32 || char.IsSurrogate(c))
                continue;

            var glyph = font.FindGlyph(c);
            if (glyph == null)
                continue;

            if (kerning)
                x += font.GetDistanceAdjustmentForPair(previous, c);
            previous = (ushort)glyph->Codepoint;

            if (glyph->Visible != 0)
            {
                var index = (int)glyph->TextureIndex;
                if ((uint)index < (uint)atlas->Textures.Size)
                {
                    var srv = (nint)atlas->Textures.Data[index].TexID.Handle;
                    var page = into.Pages.IndexOf(srv);
                    if (page < 0)
                    {
                        page = into.Pages.Count;
                        into.Pages.Add(srv);
                    }

                    into.Glyphs.Add(new LaidGlyph
                    {
                        X0 = x + glyph->X0,
                        Y0 = (line * native->FontSize) + glyph->Y0,
                        X1 = x + glyph->X1,
                        Y1 = (line * native->FontSize) + glyph->Y1,
                        Uv0 = new Vector2(glyph->U0, glyph->V0),
                        Uv1 = new Vector2(glyph->U1, glyph->V1),
                        Page = page,
                        Line = line,
                        Colored = glyph->Colored != 0,
                    });
                }
            }

            x += glyph->AdvanceX;
        }

        into.LineWidths.Add(x);
        return true;
    }

    private static void Cleanup()
    {
        Requested.Clear();
        Scripts.Clear();
        sharpFace?.Dispose();
        sharpFace = null;
        sharpFaceMissing = false;
    }
}
