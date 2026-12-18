using NoireLib.Helpers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using TerraFX.Interop.DirectX;
using BgObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.BgObject;
using ModelResourceHandle = FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.ModelResourceHandle;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using SceneObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;
using SceneWorld = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.World;

namespace NoireLib.Draw3D.Core;

// The game's world as shadow casters for Draw3D's lights: each visible background object within reach of a shadowed
// light, read from the game's scene graph on the framework thread, and drawn from Draw3D's own copy of its model (the
// archive's file, most detailed level, positions only). The game culls its own draws to the camera; this does not, so
// what stands behind the camera still shades what is in view, and an object moved shades from where it now stands on
// the next frame. Meshes the game draws with water, decal, fog or light shaft materials cast nothing.
internal sealed unsafe class GameShadowWorld : IDisposable
{
    internal readonly record struct Placement(string Path, Matrix4x4 World, Vector3 Center, float Radius);

    internal sealed class ShadowMesh
    {
        public ID3D11Buffer* Vb;
        public ID3D11Buffer* Ib;
        public uint IndexCount;

        public void Release()
        {
            ComPtrUtil.Release(ref Vb);
            ComPtrUtil.Release(ref Ib);
        }
    }

    private sealed record Geometry(Vector3[] Positions, uint[] Indices);

    private sealed class MeshSlot
    {
        public Task<Geometry?>? Load;
        public ShadowMesh? Mesh;
        public bool Failed;
        public long LastUsed;
    }

    // A bound on the scene walk, far above any real scene.
    private const int MaxObjects = 1 << 16;

    // The reach given an object whose model states no bounds.
    private const float UnknownRadius = 10f;

    // Meshes no light asked for in this many frames are let go.
    private const long EvictFrames = 1800;

    private static readonly HashSet<string> NoShadowPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        "water.shpk", "river.shpk", "bgdecal.shpk", "verticalfog.shpk", "lightshaft.shpk", "watercaustics.shpk",
    };

    private readonly object gate = new();
    private Vector4[] lights = [];
    private Placement[] placements = [];
    private readonly List<Placement> walked = new();
    private int walkedHash;
    private int publishedHash;
    private int visited;

    private readonly Dictionary<(nint Handle, uint Id), string> paths = new();
    private readonly Dictionary<string, MeshSlot> meshes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> MaterialCasts = new(StringComparer.OrdinalIgnoreCase);
    private long frame;

    // Render thread: the shadowed lights, centre and range. The framework thread collects around them.
    public void SetLights(List<Vector4> spheres)
    {
        lock (gate)
            lights = spheres.ToArray();
    }

    // Render thread: the objects the last walk found. Replaced, never changed, by the next walk that differs.
    public Placement[] Placements
    {
        get
        {
            lock (gate)
                return placements;
        }
    }

    public int MeshCount => meshes.Count;

    // Framework thread, where the scene graph is safe to walk.
    public void Collect()
    {
        Vector4[] around;
        lock (gate)
            around = lights;

        walked.Clear();
        walkedHash = 0;
        var world = SceneWorld.Instance();
        if (world != null && around.Length > 0)
        {
            visited = 0;
            Walk(((SceneObject*)world)->ChildObject, around);
        }

        if (walkedHash == publishedHash && walked.Count == placements.Length)
            return;

        var next = walked.ToArray();
        lock (gate)
            placements = next;
        publishedHash = walkedHash;
    }

    // Siblings form a ring.
    private void Walk(SceneObject* first, Vector4[] around)
    {
        var current = first;
        while (current != null && visited++ < MaxObjects)
        {
            if (current->GetObjectType() == SceneObjectType.BgObject)
                Visit((BgObject*)current, around);

            if (current->ChildObject != null)
                Walk(current->ChildObject, around);

            current = current->NextSiblingObject;
            if (current == first)
                break;
        }
    }

    private void Visit(BgObject* bg, Vector4[] around)
    {
        var handle = bg->ModelResourceHandle;
        if (handle == null || !bg->DrawObject.IsVisible)
            return;

        var obj = &bg->DrawObject.Object;
        Vector3 position = obj->Position;
        Vector3 scale = obj->Scale;
        Quaternion rotation = obj->Rotation;
        var world = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation) * Matrix4x4.CreateTranslation(position);

        Vector3 center;
        float radius;
        if (handle->AxisAlignedBounds != null)
        {
            Vector3 min = handle->AxisAlignedBounds->Min;
            Vector3 max = handle->AxisAlignedBounds->Max;
            center = Vector3.Transform((min + max) * 0.5f, world);
            radius = (max - min).Length() * 0.5f * MathF.Max(MathF.Abs(scale.X), MathF.Max(MathF.Abs(scale.Y), MathF.Abs(scale.Z)));
        }
        else
        {
            center = position;
            radius = UnknownRadius;
        }

        var reached = false;
        foreach (var light in around)
        {
            var reach = light.W + radius;
            if (Vector3.DistanceSquared(center, new Vector3(light.X, light.Y, light.Z)) <= reach * reach)
            {
                reached = true;
                break;
            }
        }

        if (!reached || PathOf(handle) is not { Length: > 0 } path)
            return;

        walked.Add(new Placement(path, world, center, radius));
        walkedHash = HashCode.Combine(walkedHash, path, world);
    }

    private string? PathOf(ModelResourceHandle* handle)
    {
        var key = ((nint)handle, handle->ResourceHandle.Id);
        if (paths.TryGetValue(key, out var known))
            return known;

        var name = handle->ResourceHandle.FileName.ToString();
        var bar = name.LastIndexOf('|');
        if (bar >= 0)
            name = name[(bar + 1)..];

        if (!name.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            return null;

        paths[key] = name;
        return name;
    }

    // Render thread, once per frame.
    public void BeginFrame()
    {
        frame++;
        if (frame % 600 != 0)
            return;

        List<string>? stale = null;
        foreach (var (path, slot) in meshes)
        {
            if (slot.Load == null && frame - slot.LastUsed > EvictFrames)
                (stale ??= new List<string>()).Add(path);
        }

        if (stale == null)
            return;

        foreach (var path in stale)
        {
            meshes[path].Mesh?.Release();
            meshes.Remove(path);
        }
    }

    // Render thread: the model's mesh once loaded, else null while it loads in the background or when it has none.
    public ShadowMesh? MeshFor(RenderDevice device, string path)
    {
        if (!meshes.TryGetValue(path, out var slot))
        {
            meshes[path] = new MeshSlot { Load = Task.Run(() => Decode(path)), LastUsed = frame };
            return null;
        }

        slot.LastUsed = frame;
        if (slot.Mesh != null || slot.Failed || slot.Load is not { IsCompleted: true } load)
            return slot.Mesh;

        slot.Load = null;
        var geometry = load.IsCompletedSuccessfully ? load.Result : null;
        slot.Mesh = geometry != null ? Upload(device, geometry) : null;
        slot.Failed = slot.Mesh == null;
        return slot.Mesh;
    }

    // Whether the model's mesh is ready to draw, without starting its load.
    public bool IsReady(string path) => meshes.TryGetValue(path, out var slot) && slot.Mesh != null;

    private static Geometry? Decode(string path)
    {
        var file = NoireService.DataManager.GetFile<GameModelFile>(path);
        if (file == null || file.Lods.Length == 0)
            return null;

        var level = file.Lods[0];
        var positions = new List<Vector3>();
        var indices = new List<uint>();
        for (var i = level.MeshIndex; i < level.MeshIndex + level.MeshCount && i < file.Meshes.Length && i < file.Declarations.Length; i++)
        {
            var mesh = file.Meshes[i];
            if (mesh.MaterialIndex < file.MaterialPaths.Length && !Casts(file.MaterialPaths[mesh.MaterialIndex]))
                continue;

            GameVertexElement? position = null;
            foreach (var element in file.Declarations[i])
            {
                if (element.Usage == GameVertexUsage.Position)
                {
                    position = element;
                    break;
                }
            }

            if (position is null)
                continue;

            var first = (uint)positions.Count;
            for (var v = 0; v < mesh.VertexCount; v++)
            {
                var p = file.ReadVertexElement(level, mesh, position.Value, v);
                positions.Add(new Vector3(p.X, p.Y, p.Z));
            }

            foreach (var index in file.ReadIndices(level, mesh))
                indices.Add(first + index);
        }

        return indices.Count >= 3 ? new Geometry(positions.ToArray(), indices.ToArray()) : null;
    }

    // A material the game draws with a package that casts no shadow. Character-relative paths are not read.
    private static bool Casts(string material)
    {
        if (material.Length == 0 || material[0] == '/')
            return true;

        return MaterialCasts.GetOrAdd(material, static path =>
        {
            var file = NoireService.DataManager.GetFile<GameMaterialFile>(path);
            return file == null || !NoShadowPackages.Contains(file.ShaderPackage);
        });
    }

    private static ShadowMesh? Upload(RenderDevice device, Geometry geometry)
    {
        var mesh = new ShadowMesh { IndexCount = (uint)geometry.Indices.Length };
        fixed (Vector3* positions = geometry.Positions)
        fixed (uint* indices = geometry.Indices)
        {
            var vbDesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(geometry.Positions.Length * sizeof(Vector3)),
                Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER,
            };
            var vbData = new D3D11_SUBRESOURCE_DATA { pSysMem = positions };
            var ibDesc = new D3D11_BUFFER_DESC
            {
                ByteWidth = (uint)(geometry.Indices.Length * sizeof(uint)),
                Usage = D3D11_USAGE.D3D11_USAGE_IMMUTABLE,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER,
            };
            var ibData = new D3D11_SUBRESOURCE_DATA { pSysMem = indices };
            ID3D11Buffer* vb = null;
            ID3D11Buffer* ib = null;
            var created = device.Device->CreateBuffer(&vbDesc, &vbData, &vb) >= 0 && device.Device->CreateBuffer(&ibDesc, &ibData, &ib) >= 0;
            mesh.Vb = vb;
            mesh.Ib = ib;
            if (!created)
            {
                mesh.Release();
                return null;
            }
        }

        return mesh;
    }

    public void Dispose()
    {
        foreach (var slot in meshes.Values)
            slot.Mesh?.Release();
        meshes.Clear();
        lock (gate)
        {
            placements = [];
            lights = [];
        }
    }
}
