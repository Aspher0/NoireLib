using NoireLib.Draw3D.Assets;
using NoireLib.Draw3D.Geometry;
using NoireLib.Draw3D.Materials;
using NoireLib.Draw3D.Scene;
using NoireLib.UI;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;

namespace NoireLib.Draw3D.Text;

// Draw thread: builds the meshes of texts that changed, or whose font was rebuilt.
// Render thread: turns each text to the camera, sizes it, and moves the fly texts along.
internal static class WorldTextService
{
    private const string DisposeKey = "NoireLib.Draw3D.WorldTextService";

    private static readonly object Sync = new();
    private static readonly List<SceneNode> Nodes = new();
    private static readonly List<SceneNode> DrawScratch = new();
    private static readonly List<SceneNode> RenderScratch = new();
    private static readonly List<SceneNode> Expired = new();
    private static readonly GlyphLayout Layout = new();
    private static readonly List<Vertex3D> Vertices = new();
    private static readonly List<uint> Indices = new();
    private static bool hooked;

    public static void Register(SceneNode node)
    {
        lock (Sync)
        {
            if (!Nodes.Contains(node))
                Nodes.Add(node);

            if (hooked || !NoireService.IsInitialized())
                return;

            NoireService.PluginInterface.UiBuilder.Draw += OnDraw;
            NoireDraw3D.OnRenderOverlay += OnRenderOverlay;
            hooked = true;
            if (!NoireLibMain.IsRegisteredOnDispose(DisposeKey))
                NoireLibMain.RegisterOnDispose(DisposeKey, Cleanup);
        }
    }

    private static void Snapshot(List<SceneNode> into)
    {
        into.Clear();
        lock (Sync)
        {
            Nodes.RemoveAll(static n => n.Destroyed || !n.HasText);
            into.AddRange(Nodes);
        }
    }

    private static void OnDraw()
    {
        Snapshot(DrawScratch);
        if (DrawScratch.Count == 0)
            return;

        try
        {
            NoireGlyphSource.Prewarm();
            foreach (var node in DrawScratch)
            {
                var style = node.TextStyle;
                var source = new GlyphSource(style.Face ?? (style.Font == TextFont.Sharp ? NoireGlyphSource.SharpFace : null));
                var step = source.Face == null ? 0f : NoireGlyphSource.StepFor(Volatile.Read(ref node.TextScreenPx), node.TextStepPx);
                if (node.TextDirty || node.TextIdentity != NoireGlyphSource.Identity(in source, step))
                    Rebuild(node, in source, step);
            }
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, "World text could not be rebuilt this frame.", "[Draw3D] ");
        }
    }

    // Left dirty while the font is not built, to be tried again next frame.
    private static void Rebuild(SceneNode node, in GlyphSource source, float step)
    {
        var text = node.Text;
        var style = node.TextStyle;
        if (string.IsNullOrEmpty(text))
        {
            node.TextDirty = false;
            Apply(node, style, null);
            return;
        }

        if (source.Face != null)
            NoireGlyphSource.Include(text);

        if (!NoireGlyphSource.TryLayout(in source, step, text, Layout))
            return;

        node.TextDirty = false;
        node.TextIdentity = Layout.Identity;
        node.TextStepPx = step;
        Apply(node, style, Layout);
    }

    // One mesh per atlas page: the first on the node, the others on children of it.
    private static void Apply(SceneNode node, WorldTextStyle style, GlyphLayout? layout)
    {
        var pages = layout?.Pages.Count ?? 0;
        var textures = new List<GpuTexture>(pages);

        for (var page = 0; page < pages; page++)
        {
            Vertices.Clear();
            Indices.Clear();
            WorldTextMesh.Build(layout!, page, style, Vertices, Indices);
            if (Indices.Count == 0)
                continue;

            GpuTexture texture;
            unsafe
            {
                texture = GpuTexture.FromSrv((TerraFX.Interop.DirectX.ID3D11ShaderResourceView*)layout!.Pages[page], 0, 0, addRef: true);
            }

            textures.Add(texture);
            var target = textures.Count == 1 ? node : PageNode(node, textures.Count - 2);
            target.SetMeshOwnedInternal(new Mesh(Vertices.ToArray(), Indices.ToArray(), keepCpuData: false, node.Name), MaterialOf(style, texture));
        }

        lock (Scene3D.GraphLock)
        {
            if (textures.Count == 0)
                node.ClearMesh();
            for (var extra = Math.Max(0, textures.Count - 1); extra < node.TextPages.Count; extra++)
                node.TextPages[extra].ClearMesh();

            // The meshes above no longer reference them.
            foreach (var old in node.TextTextures)
                old.Dispose();
            node.TextTextures.Clear();
            node.TextTextures.AddRange(textures);
        }
    }

    private static SceneNode PageNode(SceneNode node, int index)
    {
        lock (Scene3D.GraphLock)
        {
            while (node.TextPages.Count <= index)
                node.TextPages.Add(node.CreateChild($"{node.Name}#page{node.TextPages.Count + 1}"));
            return node.TextPages[index];
        }
    }

    private static Material MaterialOf(WorldTextStyle style, GpuTexture texture)
    {
        var material = new Material
        {
            Domain = MaterialDomain.Unlit,
            Blend = BlendMode.Premultiplied,
            Texture = texture,
            Cull = CullMode.None,
            Depth = style.Occluded ? DepthMode.TestOnly : DepthMode.Ignore,
            OccludedAlpha = style.OccludedAlpha,
            FadeStart = style.FadeStart,
            FadeEnd = style.FadeEnd,
        };

        return style.Material?.Invoke(material) ?? material;
    }

    private static void OnRenderOverlay(FrameContext frame)
    {
        Snapshot(RenderScratch);
        Expired.Clear();

        foreach (var node in RenderScratch)
        {
            try
            {
                Place(node, in frame);
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "A world text could not be placed this frame.", "[Draw3D] ");
            }
        }

        foreach (var node in Expired)
            node.Destroy();
        Expired.Clear();
    }

    private static void Place(SceneNode node, in FrameContext frame)
    {
        var style = node.TextStyle;
        var opacity = 1f;
        var pop = 1f;

        if (node.Fly is { } fly)
        {
            if (node.FlyStart < 0f)
                node.FlyStart = frame.Time;

            var age = frame.Time - node.FlyStart;
            if (age >= fly.Duration)
            {
                Expired.Add(node);
                return;
            }

            WorldTextMesh.Fly(fly, age, out var travelled, out opacity, out pop);
            node.LocalPosition = node.FlyOrigin + travelled;
            SetOpacity(node, opacity);
        }

        var position = node.WorldMatrix.Translation;
        var size = MathF.Max(style.Size, 1e-4f);
        var rotation = Quaternion.Identity;
        var facing = style.Facing != TextFacing.World;

        if (frame.TryWorldPerPixel(position, out var worldPerPixel, out var right, out var up))
        {
            if (style.ScreenPixels > 0f)
                size = style.ScreenPixels * worldPerPixel;

            // The draw thread picks the atlas size from this.
            Volatile.Write(ref node.TextScreenPx, worldPerPixel > 1e-9f ? size / worldPerPixel : 0f);

            if (facing)
            {
                // Whichever way the axes came out, the text reads left to right and stands upright on screen.
                if (frame.TryWorldToScreen(position, out var at) && frame.TryWorldToScreen(position + (right * size), out var toRight)
                    && frame.TryWorldToScreen(position + (up * size), out var toUp))
                {
                    if (toRight.X < at.X)
                        right = -right;
                    if (toUp.Y > at.Y)
                        up = -up;
                }

                rotation = WorldTextMesh.Facing(style.Facing, right, up);
            }
        }
        else
        {
            facing = false; // nowhere to turn to: the camera sits on the text
        }

        size *= pop;
        lock (Scene3D.GraphLock)
        {
            if (node.Destroyed || (node.FacingActive == facing && node.FacingRotation == rotation && node.FacingScale == size))
                return;

            node.FacingActive = facing;
            node.FacingRotation = rotation;
            node.FacingScale = size;
            node.InvalidateGroupBounds(includeSelf: true);
            node.SceneRef?.PickIndex?.NotifyChanged(node);
            foreach (var page in node.TextPages)
                node.SceneRef?.PickIndex?.NotifyChanged(page);
        }
    }

    private static void SetOpacity(SceneNode node, float opacity)
    {
        var tint = new Vector4(1f, 1f, 1f, opacity);
        lock (Scene3D.GraphLock)
        {
            if (node.Renderer is { } renderer)
                renderer.Tint = tint;
            foreach (var page in node.TextPages)
            {
                if (page.Renderer is { } pageRenderer)
                    pageRenderer.Tint = tint;
            }
        }
    }

    private static void Cleanup()
    {
        lock (Sync)
        {
            if (hooked && NoireService.IsInitialized())
            {
                NoireService.PluginInterface.UiBuilder.Draw -= OnDraw;
                NoireDraw3D.OnRenderOverlay -= OnRenderOverlay;
            }

            hooked = false;
            Nodes.Clear();
        }
    }
}
