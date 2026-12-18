using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using NoireLib.Helpers;
using System;
using System.Collections.Generic;
using System.Numerics;
using GameCameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;
using GameControl = FFXIVClientStructs.FFXIV.Client.Game.Control.Control;
using KernelDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;
using RenderManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Manager;
using RenderTargetManager = FFXIVClientStructs.FFXIV.Client.Graphics.Render.RenderTargetManager;

namespace NoireLib.Draw3D.Core;

// Every read goes through named fields on Instance() singletons. COM lifetime is the callers' concern.
internal static unsafe class GameRenderSources
{
    internal readonly record struct BackBufferInfo(nint Texture, uint Width, uint Height);

    internal readonly record struct DepthTextureInfo(nint Texture, nint GameSrv, uint ActualWidth, uint ActualHeight, uint AllocatedWidth, uint AllocatedHeight);

    internal struct CameraData
    {
        // One frame ahead of the camera the game draws with.
        public Matrix4x4 View;
        public Matrix4x4 Proj;
        // Role unknown. Diagnostics only.
        public Matrix4x4 Proj2;
        public Matrix4x4 ControlViewProj;
        public Vector3 Origin;
        public bool HasRenderCamera;
        public bool HasControlViewProj;
        // Expected false/false: reversed-Z, infinite far.
        public bool StandardZ, FiniteFarPlane;
        public float NearPlane, FarPlane, Fov, AspectRatio;
    }

    // Unvalidated IUnknown. Callers QueryInterface.
    public static void* GetDeviceUnknown()
    {
        var kernel = KernelDevice.Instance();
        void* raw = kernel != null ? kernel->D3D11Forwarder : null;

        if (raw == null && NoireService.IsInitialized())
            raw = (void*)NoireService.PluginInterface.UiBuilder.DeviceHandle;

        return raw;
    }

    public static bool TryGetBackBuffer(out BackBufferInfo info)
    {
        info = default;

        var kernel = KernelDevice.Instance();
        if (kernel == null || kernel->SwapChain == null)
            return false;

        var swapChain = kernel->SwapChain;
        var backBuffer = swapChain->BackBuffer;
        if (backBuffer == null || backBuffer->D3D11Texture2D == null)
            return false;

        if (swapChain->Width == 0 || swapChain->Height == 0)
            return false;

        info = new BackBufferInfo((nint)backBuffer->D3D11Texture2D, swapChain->Width, swapChain->Height);
        return true;
    }

    public static bool TryGetDepthTexture(out DepthTextureInfo info)
    {
        info = default;

        var rtm = RenderTargetManager.Instance();
        if (rtm == null)
            return false;

        var depth = rtm->DepthStencil;
        if (depth == null || depth->D3D11Texture2D == null)
            return false;

        if (depth->ActualWidth == 0 || depth->ActualHeight == 0)
            return false;

        info = new DepthTextureInfo(
            (nint)depth->D3D11Texture2D,
            (nint)depth->D3D11ShaderResourceView,
            depth->ActualWidth,
            depth->ActualHeight,
            depth->AllocatedWidth == 0 ? depth->ActualWidth : depth->AllocatedWidth,
            depth->AllocatedHeight == 0 ? depth->ActualHeight : depth->AllocatedHeight);
        return true;
    }

    public static bool TryGetSwapChainDepthTexture(out DepthTextureInfo info)
    {
        info = default;

        var kernel = KernelDevice.Instance();
        if (kernel == null || kernel->SwapChain == null)
            return false;

        var depth = kernel->SwapChain->DepthStencil;
        if (depth == null || depth->D3D11Texture2D == null || depth->ActualWidth == 0 || depth->ActualHeight == 0)
            return false;

        info = new DepthTextureInfo(
            (nint)depth->D3D11Texture2D,
            (nint)depth->D3D11ShaderResourceView,
            depth->ActualWidth,
            depth->ActualHeight,
            depth->AllocatedWidth == 0 ? depth->ActualWidth : depth->AllocatedWidth,
            depth->AllocatedHeight == 0 ? depth->ActualHeight : depth->AllocatedHeight);
        return true;
    }

    public static bool TryGetCamera(out CameraData data)
    {
        data = default;

        var manager = GameCameraManager.Instance();
        if (manager != null)
        {
            var active = manager->GetActiveCamera();
            if (active != null)
            {
                var sceneCamera = active->SceneCamera;
                var renderCamera = sceneCamera.RenderCamera;
                if (renderCamera != null)
                {
                    data.View = renderCamera->ViewMatrix;
                    data.Proj = renderCamera->ProjectionMatrix;
                    data.Proj2 = renderCamera->ProjectionMatrix2;
                    data.Origin = renderCamera->Origin;
                    data.StandardZ = renderCamera->StandardZ;
                    data.FiniteFarPlane = renderCamera->FiniteFarPlane;
                    data.NearPlane = renderCamera->NearPlane;
                    data.FarPlane = renderCamera->FarPlane;
                    data.Fov = renderCamera->FoV;
                    data.AspectRatio = renderCamera->AspectRatio;
                    data.HasRenderCamera = true;
                }
            }
        }

        var control = GameControl.Instance();
        if (control != null)
        {
            data.ControlViewProj = control->ViewProjectionMatrix;
            data.HasControlViewProj = true;
        }

        return data.HasRenderCamera || data.HasControlViewProj;
    }

    private const float PlateRectPadding = 6f;

    private static Vector4 Union(in Vector4 a, in Vector4 b)
        => new(MathF.Min(a.X, b.X), MathF.Min(a.Y, b.Y), MathF.Max(a.Z, b.Z), MathF.Max(a.W, b.W));

    // Any failure returns 0 rects, leaving plates on top for that frame.
    public static int CollectNamePlateRects(Vector4[] rects, float[] distances, int max, Vector2 displaySize, float[]? rawDistances = null)
    {
        if (displaySize.X <= 0 || displaySize.Y <= 0)
            return 0;

        try
        {
            var uiModule = UIModule.Instance();
            if (uiModule == null)
                return 0;

            var ui3d = uiModule->GetUI3DModule();
            if (ui3d == null)
                return 0;

            if (!AddonHelper.TryGetAddon<AddonNamePlate>("NamePlate", out var addon) || !addon->AtkUnitBase.IsVisible)
                return 0;

            var count = 0;
            var plateAddon = (AtkUnitBase*)addon;
            var infoCount = ui3d->NamePlateObjectInfoCount;
            var infoPointers = ui3d->NamePlateObjectInfoPointers;
            for (var i = 0; i < infoCount && i < infoPointers.Length && count < max && count < rects.Length; i++)
            {
                var info = infoPointers[i].Value;
                if (info == null)
                    continue;

                int plateIndex = info->NamePlateIndex;
                if (plateIndex < 0 || plateIndex >= 50)
                    continue;

                ref var plate = ref addon->NamePlateObjectArray[plateIndex];
                if (!plate.IsVisible)
                    continue;

                // Container and collision box. Undershooting leaves an overhanging name on top of a covered plate.
                var hasRect = new NoireAddonNode(plateAddon, (AtkResNode*)plate.NameplateCollision).TryGetScreenRect(out var rect);
                if (new NoireAddonNode(plateAddon, plate.NameContainer).TryGetScreenRect(out var containerRect))
                {
                    rect = hasRect ? Union(rect, containerRect) : containerRect;
                    hasRect = true;
                }

                if (!hasRect)
                    continue;

                // Absorbs the plate's drift between this framework-thread read and the present-time composite.
                rect = new Vector4(rect.X - PlateRectPadding, rect.Y - PlateRectPadding, rect.Z + PlateRectPadding, rect.W + PlateRectPadding);

                // DistanceFromCamera is squared. NamePlatePos reads as the world origin.
                var plateDistanceSq = info->DistanceFromCamera;
                if (plateDistanceSq <= 0f)
                    continue;

                if (rawDistances != null)
                    rawDistances[count] = plateDistanceSq;

                distances[count] = MathF.Sqrt(plateDistanceSq);
                rects[count++] = new Vector4(
                    rect.X / displaySize.X, rect.Y / displaySize.Y,
                    rect.Z / displaySize.X, rect.W / displaySize.Y);
            }

            return count;
        }
        catch (System.Exception)
        {
            return 0;
        }
    }

    public static int CollectVisibleAddonRects(Vector4[] rects, int startIndex, int max, Vector2 displaySize)
    {
        if (displaySize.X <= 0 || displaySize.Y <= 0)
            return 0;

        try
        {
            var count = 0;

            foreach (var addon in AddonHelper.VisibleAddons(displaySize))
            {
                if (count >= max || startIndex + count >= rects.Length)
                    break;

                var rect = addon.ScreenRect;
                rects[startIndex + count] = new Vector4(
                    rect.X / displaySize.X, rect.Y / displaySize.Y,
                    rect.Z / displaySize.X, rect.W / displaySize.Y);
                count++;
            }

            return count;
        }
        catch (System.Exception)
        {
            return 0;
        }
    }

    // Framework thread only.
    public static void CollectActorExclusions(List<ExcludeVolume> into, int max, Func<IGameObject, bool>? include, float radiusScale)
    {
        if (into == null || max <= 0 || !NoireService.IsInitialized())
            return;

        try
        {
            var predicate = include ?? DefaultActorInclude;
            var objects = NoireService.ObjectTable;
            for (var i = 0; i < objects.Length && into.Count < max; i++)
            {
                var obj = objects[i];
                if (obj == null || !predicate(obj))
                    continue;

                // Only selects where the stencil exclusion applies. Must contain the whole XZ footprint.
                var radius = (obj.HitboxRadius > 0f ? obj.HitboxRadius : 0.5f) + 0.8f;

                into.Add(new ExcludeVolume(obj.Position, radius * radiusScale));
            }
        }
        catch (System.Exception)
        {
        }
    }

    // Framework thread only.
    public static void CollectActorExclusions(List<ExcludeVolume> into, int max, Func<IGameObject, ExcludeVolume?> selector)
    {
        if (into == null || selector == null || max <= 0 || !NoireService.IsInitialized())
            return;

        try
        {
            var objects = NoireService.ObjectTable;
            for (var i = 0; i < objects.Length && into.Count < max; i++)
            {
                var obj = objects[i];
                if (obj == null)
                    continue;

                if (selector(obj) is { } volume)
                    into.Add(volume);
            }
        }
        catch (System.Exception)
        {
        }
    }

    private static bool DefaultActorInclude(IGameObject o)
        => o.ObjectKind is ObjectKind.Pc or ObjectKind.BattleNpc or ObjectKind.EventNpc;

    internal readonly record struct GamePixelShader(nint DirectXObject);

    // Identity of one of the renderer's shader packages: changes when the package is reloaded.
    public static nint PackageIdentity(int package)
    {
        var handle = PackageHandle(package);
        return handle != null ? (nint)handle->ShaderPackage : 0;
    }

    // The pixel shaders of Render.ShaderManager's package at that index, in file order, as the D3D objects the game binds.
    public static bool CollectPackagePixelShaders(int package, List<GamePixelShader> into)
    {
        into.Clear();

        var handle = PackageHandle(package);
        if (handle == null || handle->ShaderPackage == null)
            return false;

        ref var shaders = ref handle->ShaderPackage->PixelShaders.Vector;
        var count = shaders.LongCount;
        for (var i = 0L; i < count; i++)
        {
            var shader = shaders[i].Value;
            if (shader == null)
            {
                into.Add(default);
                continue;
            }

            into.Add(new GamePixelShader((nint)shader->DirectXObject));
        }

        return true;
    }

    internal static ReadOnlySpan<byte> FindVertexShaderBytecode(nint directXObject)
    {
        var manager = RenderManager.Instance();
        if (directXObject == 0 || manager == null)
            return default;

        var handles = manager->ShaderManager.ShaderPackageResourceHandles;
        foreach (var pointer in handles)
        {
            var handle = pointer.Value;
            if (handle == null || handle->ShaderPackage == null)
                continue;

            ref var shaders = ref handle->ShaderPackage->VertexShaders.Vector;
            for (var i = 0L; i < shaders.LongCount; i++)
            {
                var shader = shaders[i].Value;
                if (shader != null && (nint)shader->DirectXObject == directXObject && shader->DxbcBlob != null
                    && shader->PVShader.DxbcBlobSize is > 0 and <= int.MaxValue)
                    return new ReadOnlySpan<byte>(shader->DxbcBlob, (int)shader->PVShader.DxbcBlobSize);
            }
        }

        return default;
    }

    private const string PostEffectFolder = "shader/sm5/posteffect/";

    // The post-effect pixel shaders the game loaded from shader/sm5/posteffect, keyed by file name without folder or
    // extension (ToneMapping, ToneAdjust, Fog_GU), as the D3D objects the game binds. A .shcd holds either stage; a pixel
    // shader is told by its vtable, read off one of the renderer's package pixel shaders.
    public static void CollectPostEffectPixelShaders(Dictionary<string, nint> into)
    {
        into.Clear();

        var pixelShaderVtable = PixelShaderVtable();
        var resources = FFXIVClientStructs.FFXIV.Client.System.Resource.ResourceManager.Instance();
        if (pixelShaderVtable == 0 || resources == null || resources->ResourceGraph == null)
            return;

        ref var container = ref resources->ResourceGraph->GetContainer(FFXIVClientStructs.FFXIV.Client.System.Resource.ResourceCategory.Shader);
        for (var i = 0; i < container.CategoryMaps.Length; i++)
        {
            var map = container[i];
            if (map == null)
                continue;

            foreach (var outer in *map)
            {
                var inner = outer.Item2.Value;
                if (inner == null)
                    continue;

                foreach (var pair in *inner)
                {
                    var handle = pair.Item2.Value;
                    if (handle == null)
                        continue;

                    var name = handle->FileName.ToString();
                    if (!name.StartsWith(PostEffectFolder, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".shcd", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var shader = ((FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.ShaderCodeResourceHandle*)handle)->Shader;
                    if (shader == null || *(nint*)shader != pixelShaderVtable)
                        continue;

                    var directX = (nint)((FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.PixelShader*)shader)->DirectXObject;
                    if (directX != 0)
                        into[name[PostEffectFolder.Length..^".shcd".Length]] = directX;
                }
            }
        }
    }

    // Every pixel shader of the renderer's packages and of the loaded post effects, as the D3D object the game binds,
    // named by the file it came from: "pointlighting.shpk ps 104", "Fog_GU.shcd". For a report.
    public static Dictionary<nint, string> NamePixelShaders()
    {
        var names = new Dictionary<nint, string>();
        var manager = RenderManager.Instance();
        if (manager == null)
            return names;

        var handles = manager->ShaderManager.ShaderPackageResourceHandles;
        for (var package = 0; package < handles.Length; package++)
        {
            var handle = handles[package].Value;
            if (handle == null || handle->ShaderPackage == null)
                continue;

            var file = handle->FileName.ToString();
            var slash = file.LastIndexOf('/');
            file = slash >= 0 ? file[(slash + 1)..] : file;
            ref var shaders = ref handle->ShaderPackage->PixelShaders.Vector;
            var count = shaders.LongCount;
            for (var i = 0L; i < count; i++)
            {
                var shader = shaders[i].Value;
                if (shader != null && shader->DirectXObject != null)
                    names[(nint)shader->DirectXObject] = $"{file} ps {i}";
            }
        }

        var posts = new Dictionary<string, nint>(StringComparer.OrdinalIgnoreCase);
        CollectPostEffectPixelShaders(posts);
        foreach (var (name, shader) in posts)
            names[shader] = $"{name}.shcd";

        return names;
    }

    // The vtable every Kernel.PixelShader carries, read off the first pixel shader of the composite package.
    private static nint PixelShaderVtable()
    {
        var handle = PackageHandle(GameShaderIdentity.BgComposite);
        if (handle == null || handle->ShaderPackage == null)
            return 0;

        ref var shaders = ref handle->ShaderPackage->PixelShaders.Vector;
        var count = shaders.LongCount;
        for (var i = 0L; i < count; i++)
        {
            var shader = shaders[i].Value;
            if (shader != null)
                return *(nint*)shader;
        }

        return 0;
    }

    private static FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.ShaderPackageResourceHandle* PackageHandle(int package)
    {
        var manager = RenderManager.Instance();
        if (manager == null)
            return null;

        var handles = manager->ShaderManager.ShaderPackageResourceHandles;
        return (uint)package < (uint)handles.Length ? handles[package].Value : null;
    }
}
