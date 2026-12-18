# NoireDraw3D

A D3D11 world renderer for Dalamud plugins. It draws 3D geometry into the game's frame, color-exact after the world's post-processing, clipped at the screen edges, and always under plugin windows. By default it composites **under the game's native UI** through a render-thread hook on the present composition. `NativeUi.Layering = OverEverything` composites over everything at present time. When it cannot render correctly it renders nothing and logs why.

## Quick start: markers in three lines

The immediate layer redraws every frame. Anything no longer requested vanishes. Call it from any per-frame callback:

```csharp
// e.g. inside the plugin's UiBuilder.Draw handler:
NoireDraw3D.Im.DrawDonut(player.Position, innerRadius: 3f, outerRadius: 5f, new Vector4(1f, 0.6f, 0.1f, 0.9f));
NoireDraw3D.Im.DrawSector(boss.Position, boss.Rotation, MathF.PI / 4f, 0f, 20f, new Vector4(1f, 0.2f, 0.2f, 0.8f));
NoireDraw3D.Im.DrawLine(a, b, width: 0.1f, new Vector4(0.3f, 0.8f, 1f, 1f));
NoireDraw3D.Im.DrawChevron(pos, facingRad: 0f, new Vector2(0.45f, 0.32f), new Vector4(0.25f, 0.6f, 1f, 0.95f));
```

Shapes default to **ground decals** that project onto the terrain, stairs and slopes like the game's telegraphs. Style them with `ImShapeStyle`:

```csharp
NoireDraw3D.Im.DrawCircle(pos, 4f, color, new ImShapeStyle
{
    Placement = ImShapePlacement.Flat,  // flat mesh instead of terrain projection
    Additive = true,                    // energy-glow blending
    IgnoreDepth = true,                 // x-ray through walls (flat shapes only)
    OutlineWidth = 0.12f,               // strong decal rim (decals)
});
```

Lines and paths keep their width through every corner. `Join` and `Cap` choose how corners and ends are drawn:

```csharp
NoireDraw3D.Im.DrawPath(points, width: 0.3f, color, closed: false, new ImShapeStyle
{
    Join = LineJoin.Round,   // Miter (default), Bevel, Round
    Cap = LineCap.Round,     // Butt (default), Square, Round
    MiterLimit = 4f,         // a miter longer than this many half widths is beveled
    RoundSegments = 8,       // segments per half turn of a round join or cap
});
```

Strokes can be dashed and colored along their length. Dashes are measured in world units along the whole path, so
they run through corners without restarting:

```csharp
NoireDraw3D.Im.DrawPath(points, 0.3f, color, style: new ImShapeStyle
{
    DashLength = 0.5f,   // 0 is a solid stroke
    DashGap = 0.3f,      // 0 uses the dash length
    DashSpeed = 1.5f,    // world units per second, the marching-ants idiom
});

// A gradient is a struct, evaluated at each point in world space.
NoireDraw3D.Im.DrawPath(points, 0.3f, new LinearGradient(points[0], points[^1], red, blue));
var mesh = MeshBuilder.Sphere(1f).WithGradient(new RadialGradient(Vector3.Zero, 1f, white, black));
```

> **Zero latency:** `Im` calls inside `Scene3D.OnPrepareFrame` or an `ISceneFeature` render *this* frame. Calls elsewhere render at most one frame late.

> **Those callbacks run on the render thread**, and on the under-UI path *inside one of the game's own D3D calls*. Touch only the scene graph, `Im` and plugin state. Read game state on the framework thread and leave the result for the callback.

## Retained scenes, the "FF14 Blender"

For long-lived content, build nodes once and mutate them. `scene.Spawn` and the `Add*` shortcuts create the node, build the mesh, attach it and track it in one call. The node **owns** the mesh:

```csharp
var scene = NoireDraw3D.MainScene;

var donut = scene.AddTorus(2f, 0.3f, Material.Lit(new Vector4(0.9f, 0.9f, 1f, 1f)), somePosition, "waymark");
// equivalently: scene.Spawn(MeshBuilder.Torus(2f, 0.3f), material, somePosition, "waymark");

// Fluent transforms chain off the returned node:
donut.At(somePosition).RotateY(angle).Scale(1.2f);

// Later, from any thread:
donut.LocalRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, angle);
donut.Visible = someCondition;

// When done: destroying the node frees its owned mesh; or dispose the whole scene at once.
donut.Destroy();
```

**The scene is an ownership scope.** `scene.Dispose()` destroys every node, disposes everything handed to `scene.Own(...)` and removes the scene from the renderer. Create more scenes with `NoireDraw3D.CreateScene("name")`. `MainScene` is permanent. `scene.Spawn(sharedMesh, material, ...)` references a caller-owned mesh, for instancing one mesh on many nodes.

`MeshBuilder` ships `Quad`, `Box`, `Disc`, `Ring`, `Sector`, `Sphere`, `Cylinder`, `Cone`, `Torus`, `Arrow` and `ExtrudePath`, unit-sized, +Y up. `new MeshBuilder()` merges primitives and raw geometry into one mesh, and `scene.Spawn(vertices, indices, ...)` takes raw vertices. Identical mesh and material combinations are instanced automatically.

### Materials

Immutable records, shared freely, with variants through `with`:

```csharp
var decal     = Material.Decal(DecalShape.Ring, new Vector4(1f, 0.5f, 0f, 0.9f),
                               shapeParams: new Vector4(0.7f, 0f, 0f, 0.6f)); // x = inner ratio, w = fill opacity
var glass     = Material.Unlit(new Vector4(0.4f, 0.8f, 1f, 0.35f), depthFade: 0.4f); // soft seam where it meets walls
var solid     = Material.Lit(new Vector4(1f, 1f, 1f, 1f));                            // opaque, z-tested against other meshes
var textured  = Material.UnlitTextured(myTexture) with { Cull = CullMode.None };
var custom    = Material.Custom("myPipeline", new Vector4(0f, 1f, 1f, 1f));           // custom HLSL via RegisterPipeline
```

> A ground decal paints its shape onto the world surface reconstructed from the game depth. **Characters** listed with `ExcludeObjects(pred)` are cut out along their **exact game-stencil silhouette**. The `ExcludeObjects` cylinders only pick which characters. The radius is safe to widen (`radiusScale`). The stencil value marking characters is `NoireDraw3D.CharacterStencilValue` (default `0x08`, see `/noire3d stencil`, 0 disables). Only characters are excluded.

- `Surface` **constrains how the decal's box may be oriented**. The shape sweeps along the box's local Y. Yaw, scale and position are kept:
  - `DecalSurface.Ground` (default): the box stays **horizontal** and projects straight down.
  - `DecalSurface.Wall`: the box stays **vertical** and projects into the wall it faces. Size the box to reach the wall.
  - `DecalSurface.Both`: **free**. Upright is ground, tipped 90 degrees is wall.
- `Projection = DecalProjection.HighestOnly` paints only the **topmost** surface per column, a tabletop and not the floor beneath. Needs `CollisionHeightMap` on (the default), `TopSurfaceThreshold` above 0, and collision on the covering object.
- `OutlineWidth` is the rim thickness, **constant in world space whatever the decal's scale**. `0` is a flat fill. Immediate-mode `Im.DrawCircle(...)` keeps a rim proportional to its radius.
- `outlineColor:` gives the border **its own colour** (`Material.Decal(shape, fill, outlineColor: rim)`, or `OutlineColor` via `with`). Unset, the rim is the decal's own colour. The immediate layer has `ImShapeStyle.OutlineColor`.
- `additive: true` on `Material.Decal(...)` (or `Blend = BlendMode.Additive`) blends additively. **Stacked coloured decals sum toward white.** A decal is never opaque.
- `DepthFade` feathers the edge where translucent shapes intersect world geometry.
- `Depth = DepthMode.Ignore` draws through walls. `WhenDepthUnavailable` decides what happens when the game's depth cannot be read.
- `TranslucentOcclusion` overrides `NoireDraw3D.TranslucentOcclusion` for this material: `SeeThroughWater` shows it under water and behind nothing else, `SeeThrough` shows it under water and behind later effects, `Occlude` lets water hide it, `null` (the default) follows the renderer. A see-through decal lands on the seabed, an occluded one on the water surface. `ImShapeStyle.TranslucentOcclusion` is the immediate-mode twin.
- `UnorderedBatching = true` collapses identical translucent markers into one instanced draw.

> **Seeing the shape.** `node.ShowDecalShape()` traces what the decal paints as a closed line on its own plane. `node.HideDecalShape()` turns it off. It follows `Shape`, `ShapeParams` and `Surface` live. The color defaults to the decal's own: `node.ShowDecalShape(new Vector4(1f, 1f, 0f, 1f))`.
>
> The projection box is the SDF's bounding square and is usually much larger than the paint. A pie's box is centred on its apex and spans twice its radius.
>
> For every decal at once, immediate shapes included, use `NoireDraw3D.Diagnostics.DecalShapeOutlines` (or `/noire3d decalshapes`).

> **Seeing the volume.** `node.ShowDecalVolume()` / `node.HideDecalVolume()` draws the decal's **projection box**. Only what falls inside it can be painted. The master switch is `NoireDraw3D.Diagnostics.DecalVolumeOutlines` (or `/noire3d decalvolumes`). The two overlays compose.

## Occlusion

By default the game world hides Draw3D content like any other geometry. Three things can be changed, on a
`Material` or on an `ImShapeStyle`.

**How much is hidden.**

```csharp
var marker = Material.Lit(color) with
{
    OccludedAlpha = 0.25f,          // behind a wall the object stays a quarter visible (0 hides it)
    OcclusionTolerance = 0.15f,     // up to 15 cm behind a surface still counts as in front of it

    OccludedFadeStart = 20f,        // the hidden part fades out between 20 and 40 units from the camera
    OccludedFadeEnd = 40f,
    OccludedDepthFadeStart = 0.5f,  // and between 0.5 and 3 units behind the surface hiding it
    OccludedDepthFadeEnd = 3f,

    FadeStart = 60f,                // the whole object fades out between 60 and 80 units from the camera
    FadeEnd = 80f,                  // wholly past 80 it is not drawn at all
};
```

An opaque material stays opaque and depth-sorted against other Draw3D objects. Its grading is how much of it
covers the game.

**What hides it.** The game's depth carries no identity, so a listed object is recognised by where it stands: a
surface inside its volume belongs to it. Characters are cut along the game's own silhouette of them.

```csharp
node.SetOcclusion(OcclusionFilter.OnlyBehindCharacters);                              // shows through the world
node.SetOcclusion(OcclusionFilter.OnlyBehind(o => o.ObjectKind == ObjectKind.Pc));    // only players hide it
node.SetOcclusion(OcclusionFilter.ThroughObjects(o => IsInMyParty(o)));               // everything but these hides it
node.SetOcclusion(OcclusionFilter.ThroughWorld(c => c.ResourcePath.Contains("/hou/"))); // shows through furniture
node.SetOcclusion(new OcclusionFilter
{
    World = true,                        // terrain, buildings, furniture
    Characters = false,                  // players, monsters, NPCs
    Listed = OccluderListing.Hide,       // what the listed ones do, overriding the two above
    Objects = o => o.ObjectKind == ObjectKind.BattleNpc,
    Colliders = c => c.LayoutObjectId == thatDoor,
    Volumes = [new OccluderVolume(center, halfExtents)],
});
node.SetOcclusion(null);                                                              // everything hides it again
```

`SetOcclusion` applies to the node's mesh and to every mesh under it. `MeshRenderer.Occlusion` sets one. A filter
is shared: its predicates run once per framework tick however many meshes use it, objects every tick and colliders
twice a second. It carries at most `OcclusionFilter.MaxVolumes` (32) volumes to the GPU, the nearest to the camera.

> **Limits.** A volume is a box or an upright cylinder, so a piece of the world is recognised by its bounding box:
> two pieces whose boxes overlap cannot be told apart there. A custom pipeline opts in by calling
> `LayerVisibility` instead of `DepthVisibility`. Ground decals ignore all of it.

## Following a game object

```csharp
node.Follow(target);                                         // sits on the skeleton's root
node.Follow(target, new FollowOptions
{
    Bone = "j_kao",                                          // the head
    Offset = new Vector3(0f, 0.4f, 0f),                      // in the bone's frame: X right, Y up, Z forward
    Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.3f),
    FollowRotation = true,                                   // off: keeps Rotation in the world
    HideWhenAbsent = true,
});
node.Follow(() => NoireService.TargetManager.Target);        // whoever is targeted, resolved every tick
node.FollowOptions = node.FollowOptions with { Bone = "j_te_r" };   // applies from the next tick
node.StopFollowing();
```

The node is placed again every framework tick. `BoneHelper.TryGetWorldTransform` is the read behind it. An unknown
bone, or an object with no skeleton, falls back to the object's own position and facing.

What is followed is read at the moment the game hands a frame to its render thread, so the node stands on the pose
that frame is drawn with, never the one before.

> **A following node can still be moved.** Moving or turning it, with the gizmo or through its transform, rewrites
> `FollowOptions.Offset` and `FollowOptions.Rotation`: it stays where it was put, relative to what it follows.

## Triggers

**A trigger volume** is an invisible box carried by a node. It raises its callbacks when a character walks in and out.

```csharp
car.OnEnterVolume(onEnter: () => OpenDoors(), onExit: () => CloseDoors());     // a box around the car's bounds

scene.CreateNode("zone").At(position).OnEnterVolume(Enter, Leave, new TriggerVolumeOptions
{
    FitToBounds = false,
    Size = new Vector3(6f, 3f, 4f),       // in the node's own space: it turns and scales with the node
    Center = new Vector3(0f, 1.5f, 0f),
    Padding = 0.5f,                       // extra reach on every side, in world units
    Body = TriggerBody.Dot,               // the default is Capsule
    Subject = () => NoireService.TargetManager.Target,   // the default is the local player
    Show = true,                          // draws the twelve edges, in InsideColor while someone is inside
});
```

The character's body is the one the client moves it with: from the feet to the top of its collision sphere
(`CharacterBodyHelper.Height`), as a line (`Dot`) or with the sphere's width (`Capsule`).

**A gaze trigger** fires by how much of the node's silhouette is left visible on screen.

```csharp
node.OnGaze(onEnter: () => Reveal(), onExit: () => Hide(), new GazeOptions
{
    VisibleFraction = 0.10f,              // 10 % of the silhouette. 0 fires on a single visible pixel
    Measure = GazeMeasure.WholeObject,    // what is off screen counts as hidden. Other Draw3D objects hide it
    MaxDistance = 60f,
    Interval = 3,                         // measured every third frame
});
var share = node.VisibleFraction;         // the last measure, 0 to 1
```

An object with no visible pixel is never looked at. The measure is made on the GPU: the node's meshes are drawn
into a depth buffer of their own and counted under occlusion queries, once whole and once with what hides them left
out. The answer arrives one to two frames later. Callbacks run on the framework thread.

## Text in the world

```csharp
var label = scene.AddText("Market board", position);                  // white, outlined, facing the camera

var sign = scene.AddText("Closed\nuntil 8", position, new WorldTextStyle
{
    Size = 0.6f,                          // height of one line, in world units
    ScreenPixels = 0f,                    // above 0: height of one line on screen, whatever the distance
    Color = new Vector4(1f, 0.9f, 0.4f, 1f),
    OutlineColor = new Vector4(0f, 0f, 0f, 0.9f),
    OutlineWidth = 0.05f,                 // share of the line height
    ShadowColor = new Vector4(0f, 0f, 0f, 0.5f),
    Facing = TextFacing.CameraUpright,    // Camera, CameraUpright or World (the node's own rotation)
    Align = TextAlign.Center,
    Font = TextFont.Sharp,                // the default is Dalamud
    Occluded = true,                      // false shows through everything
    OccludedAlpha = 0.25f,                // what is left where the world hides it
});

sign.Text = "Open";                                       // rebuilt on the next frame
sign.TextStyle = sign.TextStyle with { Size = 1f };
```

A text is a `SceneNode`: it follows, is picked, moved and destroyed like any other. `WorldTextStyle.Material` has
the last word on the material.

| `TextFont` | Glyphs |
|---|---|
| `Dalamud` | The interface font, from Dalamud's atlas, at the size the user set. |
| `Sharp` | Dalamud's own face (Noto Sans CJK JP Medium) built at 16 to 128 px. A text takes the first size at least as tall as it stands on screen, so a glyph is never stretched up. |

`WorldTextStyle.Face` takes a `NoireFont` of the plugin's own and takes over from `Font`. Like `Sharp`, it is built
at every size in the background and cached on disk, so a later session loads it without rasterizing.

```csharp
var face = NoireFont.FromFile(@"C:\fonts\face.ttf");     // one instance, kept and shared
scene.AddText("Market board", position, new WorldTextStyle { Face = face });
```

`Sharp` starts building with the first text of any font. A text whose face is not built yet waits for it rather
than draw soft; while a size builds, the nearest built size draws. Chinese, Japanese and Korean characters are
added to `Sharp` and to a `Face` as texts use them.

**A fly text** leaves, fades and removes itself.

```csharp
scene.SpawnFlyText("1 250", position);

scene.SpawnFlyText("Critical!", position, new FlyTextOptions
{
    Style = new WorldTextStyle { Size = 0.7f, Color = new Vector4(1f, 0.5f, 0.2f, 1f) },
    Duration = 1.4f,
    Velocity = new Vector3(0.4f, 2f, 0f),
    Gravity = new Vector3(0f, -3f, 0f),   // bends the path into an arc
    FadeIn = 0.08f,
    FadeOut = 0.5f,
    PopScale = 1.5f,
    PopDuration = 0.15f,
});
```

## Importing models (glTF)

```csharp
var model = await GltfLoader.LoadAsync(@"C:\models\prop.glb");
model.AttachTo(NoireDraw3D.MainScene);      // O(1), any thread
model.Root.LocalPosition = spawnPosition;
// ...
model.Dispose();                            // detaches and releases its meshes/textures
```

One import, many copies. A copy draws the model's own meshes and textures, so a hundred of them cost one set of
GPU memory and batch into the same draw calls:

```csharp
var model = await scene.LoadModelAsync(path, position);
for (var i = 1; i < 100; i++)
    model.Instantiate(scene, position + new Vector3(i * 5f, 0f, 0f));
```

The root is one object: `model.Root.MakeSelectable()` makes the whole model hover, click and select as one, and
`CullAsGroup` (set on import) culls it in one test.

Blender's *File > Export > glTF 2.0* works as is. **PBR materials are shaded**: authored metallic, a metallic-roughness or normal texture, an emissive factor or an alpha cutoff routes through `GltfPbrPipeline`. `KHR_materials_unlit` maps to the Unlit domain. Plain base-color materials stay on the lit shader, their factor converted from linear light. Both batch. The base color texture transform (`KHR_texture_transform`) is baked into the vertices. Grayscale images expand to four channels. Dropped and logged per file: emissive textures, separate occlusion maps, specular-glossiness (approximated), transmission and clearcoat, skins, animations. **FBX:** convert with `FBX2glTF` or Blender.

> **Vertex colors are off by default.** FFXIV-derived exports carry a `COLOR_0` channel the game uses as shader data (wetness, wind and blend masks). Pass `importVertexColors: true` only for assets that author vertex colors.

**Level of detail (opt-in).** `generateLods: true` builds a chain of coarser meshes by quadric-error decimation. The renderer draws the level fitting the object's screen size. Culling, picking and bounds use the full-resolution mesh.

## Game models, scenes and level layers

The game's files decode straight out of the archives. The parsers (`GameModelFile`, `GameMaterialFile`, `LayerGroupHelper`) live in `Helpers/GameData`. The loaders below turn them into meshes and materials.

```csharp
GameModelMesh[] meshes = GameModelLoader.Load("bgcommon/hou/indoor/general/0001/bgparts/fun_b0_m0001.mdl");

// A scene places several models, nested scenes included, each at its scene-local transform.
GameScenePart[] parts = GameSceneLoader.Load("bgcommon/hou/indoor/general/0116/asset/fun_b0_m0116.sgb");

// A level file's parts stand at world positions; the filter picks its layers.
GameScenePart[] level = GameSceneLoader.Load("bg/ffxiv/sea_s1/twn/s1t1/level/bg.lgb",
    layer => layer.Name.Contains("ship", StringComparison.OrdinalIgnoreCase));
```

`GameSceneLoader` decodes each model once and shares its meshes. A whole `bg.lgb` is thousands of models: filter its layers.

## Performance

Everything lives on `NoireDraw3D.Performance` or a `Configure(c => c.Performance...)` batch. Every knob is opt-in:

```csharp
var model = await scene.LoadModelAsync(path, generateLods: true); // build the LOD chain at import

NoireDraw3D.Performance.Lod = true;             // use LOD chains where present (default on; no-op without a chain)
NoireDraw3D.Performance.LodBias = 1f;           // >1 = drop detail sooner; <1 = keep it longer
NoireDraw3D.Performance.LodScreenRadii = new[]{160f, 60f, 22f}; // px radii where each LOD takes over

NoireDraw3D.Performance.MaxDrawDistance = 0f;   // 0 = unlimited; else skip objects past this (world units)
NoireDraw3D.Performance.MinScreenPixels = 0f;   // 0 = off; else skip objects smaller than this on screen

NoireDraw3D.Performance.Supersample = 1f;       // 1 = off; 2 = 2x2 SSAA (fixes distance shimmer, 4x the layer fill)

NoireDraw3D.Performance.BatchedObjectConstants = true;  // default on: single draws ride the instanced route. The
                                                        // object CB re-uploads only when material params change
NoireDraw3D.Performance.PickBroadPhase = true;  // default on: picking walks a per-scene tree instead of every node

NoireDraw3D.Performance.OcclusionCulling = true;       // default on: stop drawing groups the game world fully hides
NoireDraw3D.Performance.OcclusionMarginDegrees = 0f;   // how far past the group the tested box reaches, as a camera angle
NoireDraw3D.Performance.OcclusionMarginMeters = 0f;    // plus a fixed reach on every side
```

LOD and the distance and size culls default off. Outlined and selected objects are exempt from the size cull. They apply to the main view only.

> **Anti-aliasing.** The layer has no MSAA. A dense mesh shimmers at a distance. `Performance.Supersample = 2` renders the layer at 2x and box-downsamples it, at 4x the fill and VRAM. Model LOD is the lighter alternative.

> **Nothing invisible is drawn.** A `LayerOpacity` of 0 skips the whole frame, render views aside. An object whose color alpha is 0 (material color times `Tint`) is skipped, unless it carries an outline. A node with `CullAsGroup` leaves the frame with its whole subtree in one frustum test.

> **Draws batch.** Items sharing a mesh and a material draw in one instanced call, in the scene pass and in both depth passes (nameplate depth, temporal resolve). Every instance of the frame is uploaded in one write. An imported opaque primitive has its triangles reordered for the GPU's vertex cache: the same triangles, fewer vertex shader runs.

> **Occlusion culling.** With `OcclusionCulling` on, each `CullAsGroup` node is tested against the game's depth through a box larger than the group, by a GPU query whose answer arrives one to two frames later. The box comes into view before the group can, so the group is drawing again by then. It hides only after three covered answers in a row. Raise the margins if a group shows late on a fast camera turn. Only the game world hides a group, never another Draw3D object. `Draw3DStats.OccludedGroups` counts them.

> **Picking is BVH-accelerated twice.** Each scene keeps a tree over its nodes' bounds, built on the first pick. A node that moves or appears afterwards is tested on its own until the tree is rebuilt. A `keepCpuData` mesh builds its triangle tree once. `Performance.PickBroadPhase = false` tests every node instead, with the same results. The last pick's cost is in `Draw3DStats.LastPickMicros` and `/noire3d stats`.

> **Many unique objects.** `BatchedObjectConstants` (default on) routes single draws through the instanced pipeline. The object constant buffer re-uploads only when material parameters change. `Draw3DStats.ObjectCbUpdates` shows the effect. `/noire3d batchcb` flips it in game. Decals and custom pipelines keep the classic path.

## Textures

```csharp
var icon = await TextureLoader.FromGameIconAsync(60073);
var png  = await TextureLoader.FromFileAsync(path);
var raw  = TextureLoader.FromRgba(pixels, width, height);
var live = ExternalTexture.FromSharedHandle(handle, ntHandle: true); // another process renders it (browser, etc.)
```

Every returned `GpuTexture` is the caller's to dispose. External shared-handle textures put a live browser screen on a quad in the world.

## Render-to-texture

```csharp
var view = NoireDraw3D.CreateRenderView(scene, new Camera3D(camPos, lookAt), 512, 512);
material = Material.UnlitTextured(view.Texture!); // minimap portals, mirrors, thumbnails
```

> A render view re-renders **this scene** from a second camera. The game world cannot be re-photographed from another angle. The closest is rendering the collision proxy below into the view.

## World-projected decals (real collision)

`Material.Decal` projects onto the depth buffer. These decals project onto the game's real collision geometry instead: terrain slopes, walls and furniture, never cut by an actor in front. **Framework thread only.** No surface returns `null`:

```csharp
// A decal that conforms to the real ground, walls and furniture under `pos`, facing up:
scene.SpawnWorldDecal(pos, Vector3.UnitY, width: 6f, height: 6f, Material.UnlitTextured(tex), depth: 3f);

// The raw collision near a point, as a mesh (debug preview, or input to caller logic):
scene.SpawnWorldGeometry(pos, radius: 20f, Material.Lit(new Vector4(0.4f, 0.8f, 1f, 0.4f)) with { Cull = CullMode.None });

// Or take the geometry and projected footprint directly.
var geo   = WorldGeometry.Collect(pos, radius: 20f);                       // terrain + models + furniture + dynamic objects
var decal = WorldGeometry.ProjectDecal(pos, Vector3.UnitY, 6f, 6f);        // clipped, UV-mapped MeshData
```

The source is the collision world a navmesh tool walks, read through `GameCollisionHelper.CollectTrianglesInBox` across every layer. `includeAnalytic: true` adds box, cylinder, sphere and plane colliders.

## Lighting with the game's lights

`LightingSource` picks which lights shade a material:

| Source | What lights it | Default for |
|---|---|---|
| `GameReplay` | The game's own lighting, replayed in Draw3D's pass: every light type, shadows, ambient occlusion, ambient, reflections, fog and tone curve. Opaque objects take part in the game's ambient occlusion, onto the world and from it. Outlines, fades, transparency and every occlusion mode keep working. | Draw3D's own objects (`Source`). |
| `GameGBuffer` | The game itself: the object is drawn into the game's G-buffer and lit as the game's own geometry, its ambient occlusion included. Draw3D's outline, hover, hidden part and fades still apply (below). | Assets loaded from the game (`GameAssetSource`), whose materials carry the game's normal and specular maps. |
| `Own` | Draw3D's fixed half-Lambert light (`Lighting.AmbientColor`, `Lighting.LightDirection`). | Nothing. Content meant to look the same everywhere. |

```csharp
NoireDraw3D.Lighting.Source = LightingSource.GameReplay;                       // Draw3D's own objects that do not choose
NoireDraw3D.Lighting.GameAssetSource = LightingSource.GameGBuffer;             // game assets that do not choose
var mat = Material.Lit(color) with { LightingSource = LightingSource.Own };     // or one material
```

`GameReplay` records the game's lighting draws each frame as the game issues them, then replays them over a G-buffer of Draw3D's objects: the same shaders, constants, textures and states, with the targets and the camera swapped for the layer's. The light is the game's own code's, for every light type.

| Member | What it does |
|---|---|
| `Draw3DLighting.Source` | Default `GameReplay`. The lights of `Lit` and glTF materials and decals that do not choose. |
| `Draw3DLighting.GameAssetSource` | Default `GameGBuffer`. The lights of materials loaded from the game's archives that do not choose. |
| `Material.LightingSource` | Null follows `Source`, or `GameAssetSource` for a game material. One of the game's sources also lights an `Unlit` material. |
| `Material.CastShadows` | Null casts when the material is opaque and not on `Own`. Casters go into the game's shadow maps: onto the world and onto each other. |
| `ImShapeStyle.LightingSource` | Null follows `Source` for grounded shapes and keeps flat ones unlit. Additive shapes stay unlit. |
| `Diagnostics.GameLighting` | Default true. Off, every material keeps Draw3D's own light. |
| `Diagnostics.ShadowMapRefresh` | Default true. A caster that moves, appears or goes away has the game redraw the cached shadow maps of the lights near it on the next frame. |
| `Stats.GameLighting` | Whether capture is active and what the last captured frame replayed. Capture idles when there is no work that could use the game's lights. |

- **GameReplay** uses the lit scene's viewport, not a smaller shadow pass. In `OverEverything` it keeps the tone-mapped color if the display pass cannot read it on the same pixel grid.
- **Translucent** materials light through a second replay layer. Each keeps the light of its own nearest surface.
- **Game assets** on `GameReplay` or `Own` draw the part the world hides at the material's hidden opacity and fade with distance, as Draw3D's own meshes do.
- **`GameGBuffer` keeps Draw3D's rules.** The game draws and lights the surface; Draw3D still draws its outline, the part of its colour above 1 (a hover highlight) over the game's light, and the part the world hides at the material's hidden opacity. Cull follows the material. The material's alpha below 1, fades and translucent (premultiplied) materials become a screen-door pattern the game's temporal resolve blends, as it does for its own fading objects. A game model's vertex alpha is its baked occlusion and never makes it transparent. `DepthMode.Ignore` draws as the geometry pass ends, over everything, at its own depth. A follower is placed where the frame being drawn puts it.
- **`GameGBuffer` falls back to `GameReplay`** for what the G-buffer cannot take: additive materials and glTF materials (their PBR maps only survive the replay). A mesh the injection has not drawn yet, newly spawned, waits for it rather than showing another way.
- **Decals** (`GroundDecal`, not additive) light with the game's surface under them. On `GameReplay` they go through a third replay layer, reading the normal and material the game wrote under each pixel. On `GameGBuffer` they are painted into the game's albedo as its geometry pass ends, and the game lights them. Characters are painted unless the decal's exclusion volumes leave them out, as under Draw3D's own light. An additive decal stays a glow.
- **Immediate shapes:** grounded shapes are decals and follow the decal rules. Flat shapes stay unlit unless their style asks.
- **Never a frame in Draw3D's own light.** Capture checks for work that could use the game's lights at the frame boundary and again before the main geometry pass. An object whose light is late for a frame is left out of that frame. Only a game light missing 30 frames in a row (loading, title screen) falls back to Draw3D's own.
- **Cost:** one G-buffer pass of the replayed objects at the layer's size, then one draw per game light, the composite and the tone curve, per layer in use. Recording stays active for three idle frames after the last request. Keeping the browser warm does not by itself request game lighting.
- **Shadows:** casters go into every shadow map the game draws. A point or spot light keeps its map from frame to frame; a caster that moves, appears or goes away near it has the game redraw it on the next frame.
  Native groups reuse the caster constants for each projection mode until the next frame. The shadow probe reports uploads and binds.
- **Limits:** glTF emission is added over the game's light.

### Draw3D lights

A node can carry a point light. The game's own light shader draws it, inside the game's lighting pass: it lights the
world and the characters as the game's lamps do, and every Draw3D object lit by the game (`GameReplay` and
`GameGBuffer`) with them.

```csharp
var lamp = scene.AddLight(position, new SceneLight { Color = new Vector3(1f, 0.85f, 0.6f), Intensity = 4f, Range = 6f });
lamp.Light!.Range = 8f;                // live
lamp.Position = newPosition;           // moving the node moves the light
```

| Member | What it does |
|---|---|
| `SceneLight.Color` | Linear RGB. Default white. |
| `SceneLight.Intensity` | The colour's strength one metre away, falling off with the square of the distance through the game's own attenuation curve. Default 1. |
| `SceneLight.Range` | Metres past which it reaches nothing. Default 5. |
| `SceneLight.Specular` | Shine on glossy surfaces, 0 for none. Default 1. |
| `SceneLight.CastShadows` | Default true. The game's world, its characters and Draw3D's casters (`Material.CastShadows`) shade what the light reaches. |
| `SceneLight.ShadowCasters` | What casts the shadow: `World`, `Characters`, `Objects` (Draw3D's casters), or any mix. Default `All`. The game's lamps each choose the world, the characters or both. |
| `NoireDraw3D.LightShadowRule` | Which lights keep their shadow each frame. `EveryLight` (default): every one that casts. `LikeTheGame`: the game's rule for its lamps (below). |
| `SceneNode.Light`, `SetLight`, `scene.AddLight` | Attach, change or remove a light. |

- **Learnt from the game.** The pixel shader is the game's, taken from one of its own shadowless point lights in a
  frame. Until the game has drawn one since the plugin loaded, Draw3D lights wait; `Stats.GameLighting` says so.
- **Shadows** are the game's own: its shadow mask shader and its shadowed light shader, both learnt from one of its
  shadowed lamps, read a map laid out as the game lays out its own (four faces, its index table, its face size, its
  depth comparison and bias). The world in the map is every visible background object near the light, read from the
  game's scene graph, so what stands out of view casts too; it is redrawn when the light, an object or a model
  changed, two lights' maps per frame at most. Characters and Draw3D's casters go in every frame, for the lights they stand within reach of. Until the game has drawn a shadowed lamp since the plugin
  loaded, Draw3D lights shine without a shadow; `Stats.GameLighting` says why.
- **The game's rule** (`LikeTheGame`): a light needs its brightest channel times its intensity above 0.3; lights
  are ranked by their distance from the player to the cube they reach; the nearest 20 within 200 m keep a shadow, and
  characters cast only for those within 75 m, up to the count the game's graphics settings allow (8, 14 or 20). The
  game also fades a newly picked lamp's shadow in over 0.4 s and shares its 20 slots with its own lamps; Draw3D does
  neither.
- **Not cast:** background objects drawn with water, decal, fog or light shaft materials, and the cut-outs of
  alpha-tested leaves and grilles (their whole card casts).
- **Limits:** the game's forward-lit surfaces (water, glass) keep their own list of lights.

## Injecting an object into the game's G-buffer

A `GameGBuffer` material is drawn into the **game's own G-buffer** every frame, inside the game's geometry pass. The game's deferred lighting then lights it like the wall beside it: every lamp, the sun, the ambient term, shadows, tonemapping and exposure.

`DrawGameLit` injects one node by hand for one frame, whatever its material's source:

```csharp
// Once per frame, for as long as the node should be game-lit. Nothing is retained between frames.
NoireDraw3D.DrawGameLit(node);
```

The node's own draw is suppressed for each submitted frame and resumes when submission stops. **Never hide it with `Visible = false`.** Hiding also removes it from picking and hover.

Submit from `Scene3D.OnPrepareFrame`. A UI callback stops when its window closes.

**Limits.** Outlines, transparency, fade, ground decals and drawing above everything are unavailable. Deferred geometry is opaque.

**Shadow casting.** With `NoireDraw3D.GameLit.CastShadows` on, each `DrawGameLit` submission casts into writable game shadow passes with a supported camera layout. Draw3D reflects the bound vertex shader or uses the legacy single-matrix layout. Retained casters follow their material and node visibility, not the camera frustum.

Both injections do nothing until a caller opts in, and lapse a few frames after the last submission.

`NoireDraw3D.GameLit` holds what gets written into each channel. Every default is measured off the game's own geometry:

| Property | What it is |
|---|---|
| `Misc` | rtv3's four channels. Red and green are `0`, as on the game's furniture; blue scales the model's baked per-vertex occlusion. |
| `ShadingModelId` | rtv0's alpha: which of the game's shading models runs over these pixels. `128` is furniture and architecture, `32` is characters. |
| `MaterialParams`, `MaterialOverride` | rtv1's scalars, and how much they replace the specular map a material samples. Red is reflection strength, green moves and scales the highlight, blue darkens the surface. |
| `MaterialCeiling` | Crossing `0.999` on red switches rtv1 into a special mode that turns the reflection green, and a specular map reaches `1.0` in places. The channels are held below this. |
| `Stencil` | The mark stamped into the stencil plane. **The game's deferred light volumes test this**. Geometry carrying no mark receives no light at all. Defaults to `Draw3DGameLit.LitStencilMark`. |
| `AlbedoOverride` | Forces a flat albedo. Black separates a wrong G-buffer from a downstream pass that never reads it. |
| `WriteColor`, `WriteDepth` | Turn off each half of what the injection writes. With depth off, the world draws over the object and the colour does not survive the pass. |

## Picking

```csharp
NoireDraw3D.PickInputGate = () => !myUiWantsTheMouse; // the caller decides when the mouse is free
var hits = NoireDraw3D.Pick(mousePos);                // nearest first; exact triangles for meshes built with keepCpuData

// Only the nearest hit: stops at the first one nothing nearer can beat, and allocates nothing.
if (NoireDraw3D.TryPickNearest(mousePos, out var hit, filter: static n => n.Interactable, maxDistance: 60f))
    Use(hit.Node, hit.Distance, hit.TriangleIndex);
```

`Pick` tests every object under the cursor exactly. `TryPickNearest` is the one to call every frame.

For something the renderer does not own (the game's collision, a navmesh, caller geometry), take the ray. It is the same ray `Pick` uses, through last frame's camera.

```csharp
if (NoireDraw3D.TryScreenToRay(mousePos, out var origin, out var direction))
{
    var hit = GameCollisionHelper.Raycast(origin, direction);
}
```

## Layer controls

| Property | What it does |
|---|---|
| `NoireDraw3D.Enabled` | Master switch (also re-arms the renderer after a fault). |
| `NoireDraw3D.LayerOpacity` | 0 to 1 fade of the whole 3D layer. |
| `NoireDraw3D.NativeUi.Layering` | **Default `UnderGameUi`.** Where the layer lands in the game's frame. `UnderGameUi` composites through a render-thread hook before the game draws its UI. The UI is always on top. `OverEverything` composites over the backbuffer at present time and can decide *per element* what the layer covers. If `UnderGameUi` misses its injection point, offscreen views still update but the layer is not painted over the HUD. |
| `NoireDraw3D.NativeUi.KeepUiOnTop` | **Default true. Only applies under `OverEverything`.** Masks the layer per pixel under the HUD, addons and nameplates. The mask is the *difference* between the present buffer before and after the game drew its UI. A frame with no injection point composites unmasked. |
| `NoireDraw3D.NativeUi.Nameplates` | **Default `DepthAware`. Honoured under both layering modes.** Whether the game's own nameplates are occluded by 3D objects in front of them. Under the game UI it stamps depth for the game's plate pass to test; over everything it gates where the `KeepUiOnTop` mask applies. `Covered` requires `OverEverything`. Fail-soft. |
| `NoireDraw3D.NativeUi.NameplateDim` | **Default 0. Only applies under `OverEverything`** with `KeepUiOnTop` on, and only to a plate `Nameplates` decided is covered. How much a covered plate still shows through: 0 = fully covered, toward 1 = faintly readable. |
| `NoireDraw3D.TranslucentOcclusion` | **Default `SeeThroughWater`.** Whether water and the other surfaces the game draws after its opaque pass hide the layer. `SeeThroughWater` occludes against the full depth except on the pixels the game's stencil marks as water (`WaterStencilBits`, 0x40), which read a copy of the depth the opaque pass left: content under water shows from above, and a prop or effect drawn in the same pass as water (a phone held in an emote) still hides content behind it. `Occlude` uses the full depth everywhere; `SeeThrough` the opaque copy everywhere. Materials and immediate shapes override it. |
| `NoireDraw3D.KeepDrawingWhenUiHidden` | Keep **the 3D layer** rendering in cutscenes, GPose and UI-hide. Affects only the layer; plugin windows are unaffected (see below). |
| `NoireDraw3D.IsGameUiHidden` | Whether the game UI is hidden (user toggle, cutscene, GPose), read from the game state whatever the overrides do. |
| `NoireDraw3D.Lighting` | `Source` and `GameAssetSource`, the lights of materials that do not choose, and the half-Lambert parameters of Draw3D's own light. |
| `NoireDraw3D.OnFault` | Raised when the self-disable ladder trips (a pipeline, feature, or the renderer disabled itself). |

> **`UnderGameUi`** composites before the game draws its UI. The UI paints over the layer and always wins. Nothing to configure.
>
> **`OverEverything`** composites after. `KeepUiOnTop` masks the layer off the UI, and a nameplate can be `Covered` or dimmed.
>
> **The mask.** FFXIV writes no UI coverage alpha. Draw3D snapshots the present buffer before and after the UI and **differences the two**. Antialiased glyph edges come out as partial coverage. Only `OverEverything` composites unmasked if the pre-UI snapshot is missing.
>
> `/noire3d uimask` reports the last pre-UI callback and, in `OverEverything`, whether the difference finds the UI.

> **Water.** The game draws water in a forward pass after its opaque G-buffer pass, and that pass writes its surface into the scene depth. Read at composite time, the depth puts a solid floor at the water line. Under `SeeThrough`, the render-thread tap copies the scene depth as the last G-buffer bind of the frame ends, and see-through content tests against that copy instead. The copy is one GPU copy of the depth texture per frame (about 8 MB at 1080p, 33 MB at 4K), taken only while see-through content drew in the last 120 frames. A frame with no copy falls back to the full depth and counts in `/noire3d stats` as `opaque depth ... missed`. `/noire3d depthwrites` lists every pass that changed the depth in one frame. `/noire3d water` flips the setting.

> **UI-hide and plugin windows.** Only Dalamud's four `Disable*UiHide` flags keep `UiBuilder.Draw` firing. NoireDraw3D **holds them for the layer's lifetime**. `KeepDrawingWhenUiHidden` decides whether the layer draws.
>
> **Dalamud then no longer auto-hides the plugin's own windows.** One line restores it:
>
> ```csharp
> public override bool DrawConditions() => !NoireDraw3D.IsGameUiHidden;
> ```
>
> `/noire3d stats` reports `skipped (ui-hidden N)`.

## Custom shaders

```csharp
var compiled = NoireDraw3D.RegisterPipeline("MyPulse", hlslSource);   // #include "Common.hlsli", vs/ps entry points
var mat = new Material { CustomPipeline = "MyPulse", Color = ... };
```

`RegisterPipeline` compiles at the call, from any thread, and returns whether it compiled. A compile error disables only that pipeline and logs the compiler output. Registering a name again replaces the pipeline live. The one it replaces is released at the next frame boundary.

A custom pipeline gets these inputs:

| Material member | Shader | Notes |
|---|---|---|
| `Texture` | `BaseTex` (t1) | Also used by the standard textured variants. |
| `AuxTexture0` | `AuxTex0` (t4) | Ignored by the standard shaders. Unbound when null, never left over from the previous draw. |
| `AuxTexture1` | `AuxTex1` (t5) | As above. |
| `ShapeParams` | `Params0` | Shared with the decal shape parameters. |
| `SurfaceParams` | `Params2` | **Not available to `GroundDecal`**, whose shader needs that register for projection data. |

A disposed texture in any slot skips the draw.

## Diagnostics: `/noire3d`

| Command | Purpose |
|---|---|
| `/noire3d validate` | Projection parity vs the game's own WorldToScreen over 10 frames (gate: <= 1 px). |
| `/noire3d probe` | Reads real depth-buffer values back at raycast points and compares them to the analytic depth map's prediction (gate: >= 90 % within 1e-3). |
| `/noire3d stats` | Frame, draw and skip counters plus GPU timings. Native shadow counters separate retained candidates, queued casters and draw calls. `pre-UI misses` counts layers kept offscreen because `UnderGameUi` missed its pass. |
| `/noire3d wire` | Wireframe toggle. Ground decals carry no mesh to wireframe (their shape lives in the pixel shader). They trace the outline of what they paint instead, the same line `ShowDecalShape()` draws. |
| `/noire3d decalshapes` | Traces what **every** decal paints as an outline, over normal rendering: retained decals and immediate-layer grounded shapes alike, including `ImDraw3D` shapes. Implied by `wire`. |
| `/noire3d cbprobe [frames]` | Camera-constant discovery report: every constant buffer observed on the upload paths, its update mechanism and VS slot, and the candidate camera windows with match errors. |
| `/noire3d gpucam` | A/B toggle between the captured GPU camera constants (default, swim-free) and the control's view-projection. The latter can lag the drawn camera by a frame. |
| `/noire3d batchcb` | A/B toggle for `Performance.BatchedObjectConstants` (singles ride the instanced route; the object CB re-uploads only on material-param changes). |
| `/noire3d heightmap` | Toggles `CollisionHeightMap`, the top-down collision height-map. Only `DecalProjection.HighestOnly` reads it. With no `HighestOnly` decal on screen there is nothing to see. Cutting characters out of decals is `ExcludeObjects` plus `CharacterStencilValue`. |
| `/noire3d decalvolumes` | Draws every decal's **projection box**, the volume its SDF is evaluated in, retained and immediate alike. `SceneNode.ShowDecalVolume()` is the per-node version. Independent of `decalshapes`. |
| `/noire3d topsurface` | Reports every link in the `DecalProjection.HighestOnly` chain (how many decals asked for it, the master switch, the threshold, the cached collision, and whether the height-map drew) then names the missing one. |
| `/noire3d reset` | Resets counters and re-arms the renderer. |
| `/noire3d ontop` | Toggles `NativeUi.Layering` (under the game UI vs over everything). |
| `/noire3d platedepth` | Toggles `NativeUi.Nameplates` (depth-aware vs always-visible nameplates). |
| `/noire3d uimask` | Reports the pre-UI callback and, with `OverEverything` and `KeepUiOnTop`, the mask's health and difference grid. |
| `/noire3d plates` | Per-nameplate policy factors from last frame, with the distances that decided them. Factor 1 on a covered plate means the mask never found its pixels. Factor 0 on a plate that should read on top means the occlusion test was wrong. |
| `/noire3d rtlog` | Captures one frame's render-target bind sequence to the log, with every bind's pixel format (injection-point diagnostics). |
| `/noire3d depthwrites` | The `rtlog` capture plus every bind that changed the scene depth, with its changed and nearer pixel counts and where the opaque-depth copy was taken. Reads the whole depth back once per bind: the frame stalls. |
| `/noire3d water` | Cycles `TranslucentOcclusion`: see through water, occlude, see through. |
| `/noire3d gamelight` | Lighting with the game's lights: game shaders known, draws captured, the last replay's outcome. The next available replay logs its draws and input substitutions and writes buffer images. Ordinary replay only logs changes in outcome. |
| `/noire3d shadowprobe` | Samples one complete frame and logs the caster queue, depth-only groups, viewports, and reflected matrix slots for tall atlases. The capture can stall that frame. |
| `/noire3d framedump [sweep [count]\|<from> [count]]` | Writes out what render-target binds produced, as images, to find the first pass where a pixel is already wrong. `sweep` (the default) spreads them across the whole frame. Bind indices shift with what is on screen. Narrow with an explicit span from the bind table that run prints. Each dump stalls the frame. |

Commands are global across plugins. Everything is also on `NoireDraw3D.Diagnostics`.

`Diagnostics.ArmCameraFrameTrace()` collects up to 480 presents or eight seconds without GPU readback.
Read it with `GetCameraFrameTrace()`. The upload-present is on the capture's clock and only compares
with other upload stamps. The main-pass columns label the early capture, not an independent read of
the game's camera. `displayedTarget` records where the draw was submitted, not its pixel coverage;
`frameBoundaryMs` is the CPU interval between callbacks. The demo arms on the first Showcase spawn
and exposes the report through its authenticated local `CameraTrace` member. The startup section
breaks down render-thread elapsed time for the first two confirmed composites (up to four attempts).
Unsubmitted rows contain only completed phases. The first 16 cold shader calls split the final
include pass, shader compiler and object-creation times; earlier source preparation remains in the
phase totals. Known built-in shaders report their variant flags; custom shader names are omitted.
No GPU work is added by the trace.

**`NoireDraw3DDemoPlugin`** in this solution is the visual showcase on this public API: the showcase gallery, the collision preview, glTF import, the gizmo backends, a scenes and decals playground, a per-object inspector and every global knob.

### Showcase over NoireRemote

The Demo publishes `Draw3DDemoV1` on an authenticated loopback listener. Discover it with
`NoireRemoteClient.Discover("Draw3DDemoV1")` and select the Demo instance. It uses a system-assigned
port and the standard [NoireRemote discovery record and bearer flow](../Remote/PROTOCOL.md).
Do not reuse another plugin's address or print the bearer token.

| HTTP member | Result |
| --- | --- |
| `GET Snapshot` | Showcase state, the latest Showcase camera and render/shadow counters. Camera is null until a Showcase frame is available. The frame ID identifies the camera sample; counters come from the renderer. |
| `POST ShadowProbe` | One full frame of shadow observations. This capture can stall that frame. |
| `POST RtLog` | One frame of render-target binds. |
| `POST GameLight` | A Game Replay trace, without image dumps. |

The full route is `/noire/v1/Draw3DDemoV1/<member>`. The probes take no arguments,
require a running Showcase, and return a request ID, status, the frame ID at arming, and bounded
report text. `Busy` means a capture is pending or cooling down. `Unavailable` and
`TimedOut` do not contain a capture. No console, log stream, file transfers or command passthrough
are exposed.

Plugin callers use `TryCaptureShadowReport`, `TryCaptureBindReport`, or
`TryCaptureGameLightingReport` on `NoireDraw3D.Diagnostics` to receive one capture directly
from the draw thread.

The Demo Diagnostics page opt-in **Measure Game Replay work** adds `replayPerformance` to
`Snapshot`. It reports the latest completed capture stamp, draw callbacks, retained records,
constant-buffer and texture copy commands, and opaque/translucent/decal replay commands
recorded versus submitted. Elapsed time is sampled once per 16 requested native capture
stamps, in both UI layering modes. The replay lists the capture it actually read, if any,
and its execution stamps.
`lastTimed` retains its own stamp, separate from the most recent counters. Replay counts exclude
explicit diagnostic copies; run benchmarks without diagnostic reports or image dumps.
Known bytes are logical resource payloads, not measured driver bandwidth; unsupported texture
layouts count separately. The switch is off on launch.

## Rules of the road

- **Ownership:** whoever creates a `Mesh` or `GpuTexture` disposes it. Disposing an asset in use is safe: draws skip it.
- **Threading:** scene mutation and asset creation are safe from any thread. `Im` calls belong in draw-cycle callbacks.
- **Camera:** the layer projects with **the exact camera constants the GPU drew the frame with**, discovered from the game's constant-buffer uploads. Falls back to the control's view-projection. `/noire3d gpucam` compares the two, `/noire3d cbprobe` reports the discovery.
- **Empty startup:** with only an empty main scene and no pending work, the native pre-UI pass keeps the camera and depth current without saving and restoring context state. The target, camera and draw hooks stay active for first use.
- **Depth:** the depth convention is derived from the game's own projection. `/noire3d probe` cross-checks it against collision. Under `TranslucentOcclusion.SeeThroughWater` (the default) water never occludes and every later surface does.
- **Failure:** everything fails soft and logs once. A failure degrades the narrowest feature.

### Optional Demo startup bytecode

The Debug Demo can embed an offline bundle for ten observed Showcase variants. Bake it on the target machine with the native compiler and Debug switches used by the Demo, then pass the absolute asset path when building the Demo:

```powershell
dotnet run --project tools/Draw3DShaderBake -c Debug -- NoireLib/Draw3D/Shaders C:/temp/draw3d-demo.n3d
dotnet build NoireDraw3DDemoPlugin/NoireDraw3DDemoPlugin.csproj -c Debug -p:NoireDraw3DDemoShaderPackPath=C:/temp/draw3d-demo.n3d
```

The Demo embeds and owns the bundle; NoireLib embeds only its normal HLSL. Other consumers may supply a trusted lookup with `NoireDraw3D.RegisterShaderBytecodeProvider` and dispose the returned registration on unload. Debug metadata is omitted from the bundle; executable and reflection chunks match the runtime compiler. Demo initialization validates the embedded bytes, expanded source, and the already-loaded compiler identity once in the background. Draw3D uses a ready exact match for normal on-thread object creation; a missing, pending, stale, unsupported, or rejected bundle uses the runtime compiler. Reload after preparing a new bundle when the shader sources, presets, or compiler change. The startup trace records usage in `usedBakedBytecode`. This does not change warmed frame work.
