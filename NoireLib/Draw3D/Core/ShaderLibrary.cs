using NoireLib.Draw3D.Materials;
using System;
using System.Collections.Generic;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// Failed pipelines render nothing.
internal sealed unsafe class ShaderPipeline : IDisposable
{
    internal ComPtr<ID3D11VertexShader> VsPtr;
    internal ComPtr<ID3D11PixelShader> PsPtr;
    internal ComPtr<ID3D11InputLayout> LayoutPtr;

    public byte Id { get; internal set; }

    public string Name { get; init; } = string.Empty;

    // Consumes the per-instance stream in input slot 1.
    public bool Instanced { get; init; }

    public ID3D11VertexShader* Vs => VsPtr.Get();

    public ID3D11PixelShader* Ps => PsPtr.Get();

    // Null for fullscreen pipelines.
    public ID3D11InputLayout* Layout => LayoutPtr.Get();

    public void Dispose()
    {
        LayoutPtr.Dispose();
        PsPtr.Dispose();
        VsPtr.Dispose();
    }
}

// A compile error disables only the owning pipeline, logged once.
internal sealed unsafe class ShaderLibrary : IDisposable
{
    private static readonly (string, string)[] InstancedDefine = { ("INSTANCED", "1") };

    // A null source is a registration that failed or a name nothing registered.
    private sealed class CustomPipeline
    {
        public string? Source;
        public bool Instancing;
        public ShaderPipeline? Plain;
        public bool PlainBuilt;
        public ShaderPipeline? Instanced;
        public bool InstancedBuilt;
    }

    private readonly Dictionary<string, ShaderPipeline?> cache = new();
    // Custom pipelines are registered from any thread and read on the render thread.
    private readonly object customLock = new();
    private readonly Dictionary<string, CustomPipeline> custom = new();
    // Custom pipelines compiled with GAME_LIT, keyed by name and instancing. Guarded by customLock.
    private readonly Dictionary<string, ShaderPipeline?> gameLitCustom = new();
    private readonly Dictionary<string, string> embedded = ShaderSourceFiles.LoadEmbeddedSources(typeof(ShaderLibrary).Assembly);
    private int nextId;

    // Every Get* returns null when the pipeline failed to compile.
    public ShaderPipeline? GetStandard(RenderDevice device, MaterialDomain domain, bool textured, bool instanced, bool opaqueDomain, bool gameLit = false)
    {
        var key = $"{domain}|{(textured ? "T" : "-")}|{(instanced ? "I" : "-")}|{(opaqueDomain ? "O" : "-")}|{(gameLit ? "G" : "-")}";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var (file, prefix) = domain switch
        {
            MaterialDomain.Lit => ("Lit.hlsl", "LIT"),
            MaterialDomain.GroundDecal => ("GroundDecal.hlsl", "DECAL"),
            _ => ("Unlit.hlsl", "UNLIT"),
        };

        var defines = new List<(string, string)>();
        if (textured)
            defines.Add(($"{prefix}_TEXTURED", "1"));
        if (instanced && domain != MaterialDomain.GroundDecal)
            defines.Add(($"{prefix}_INSTANCED", "1"));
        if (opaqueDomain && domain != MaterialDomain.GroundDecal)
            defines.Add(("OPAQUE_DOMAIN", "1"));
        if (gameLit)
            defines.Add(("GAME_LIT", "1"));

        var pipeline = Compile(device, key, GetSource(file), defines, instanced, createLayout: true);
        cache[key] = pipeline;
        return pipeline;
    }

    // A mesh in the game's G-buffer: draws what the game cannot, a colour above 1 and the part the world hides, that
    // part in the replay's light when gameLit.
    public ShaderPipeline? GetInjectedCompanion(RenderDevice device, bool gameLit)
    {
        var key = gameLit ? "Lit|Injected|G" : "Lit|Injected";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var defines = gameLit
            ? new[] { ("OPAQUE_DOMAIN", "1"), ("INJECTED", "1"), ("GAME_LIT", "1") }
            : new[] { ("OPAQUE_DOMAIN", "1"), ("INJECTED", "1") };
        var pipeline = Compile(device, key, GetSource("Lit.hlsl"), defines, instanced: false, createLayout: true);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetComposite(RenderDevice device)
    {
        const string key = "Composite";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pipeline = Compile(device, key, GetSource("Composite.hlsl"), null, instanced: false, createLayout: false);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetTemporalResolve(RenderDevice device)
    {
        const string key = "TemporalResolve";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pipeline = Compile(device, key, GetSource("TemporalResolve.hlsl"), null, instanced: false, createLayout: false);
        cache[key] = pipeline;
        return pipeline;
    }

    // Positions only: a game model's own copy (12-byte vertices) or a Draw3D mesh read with its own stride.
    public ShaderPipeline? GetLightShadowDepth(RenderDevice device)
    {
        const string key = "LightShadowDepth";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pipeline = Compile(device, key, GetSource("LightShadowDepth.hlsl"), null, instanced: false, createLayout: true, positionOnly: true);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetLightVolume(RenderDevice device)
    {
        const string key = "LightVolume";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pipeline = Compile(device, key, GetSource("LightVolume.hlsl"), null, instanced: false, createLayout: true);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetGameLitCoverage(RenderDevice device)
    {
        const string key = "GameLitCoverage";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pipeline = Compile(device, key, GetSource("GameLitCoverage.hlsl"), null, instanced: false, createLayout: false);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetGameGBuffer(RenderDevice device, bool textured, bool maps)
    {
        var key = $"GameGBuffer{(textured ? "_T" : string.Empty)}{(maps ? "_M" : string.Empty)}";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var defineList = new List<(string, string)>(2);
        if (textured)
            defineList.Add(("GBUFFER_TEXTURED", "1"));
        if (maps)
            defineList.Add(("GBUFFER_MAPS", "1"));

        var defines = defineList.Count > 0 ? defineList : null;
        var pipeline = Compile(device, key, GetSource("GameGBuffer.hlsl"), defines, instanced: false, createLayout: true);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetGameGBufferGltf(RenderDevice device)
    {
        const string key = "GameGBuffer_Gltf";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pipeline = Compile(device, key, GetSource("GameGBuffer.hlsl"), [("GBUFFER_GLTF", "1")], instanced: false, createLayout: true);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetGroundDecalReplay(RenderDevice device, bool textured)
    {
        var key = textured ? "GroundDecal_Replay_T" : "GroundDecal_Replay";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var defines = textured ? new[] { ("DECAL_REPLAY", "1"), ("DECAL_TEXTURED", "1") } : new[] { ("DECAL_REPLAY", "1") };
        var pipeline = Compile(device, key, GetSource("GroundDecal.hlsl"), defines, instanced: false, createLayout: true);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetGroundDecalGBuffer(RenderDevice device, bool textured)
    {
        var key = textured ? "GroundDecal_GBuffer_T" : "GroundDecal_GBuffer";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var defines = textured ? new[] { ("DECAL_GBUFFER", "1"), ("DECAL_TEXTURED", "1") } : new[] { ("DECAL_GBUFFER", "1") };
        var pipeline = Compile(device, key, GetSource("GroundDecal.hlsl"), defines, instanced: false, createLayout: true);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetShadowDepth(RenderDevice device)
    {
        const string key = "ShadowDepth";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pipeline = Compile(device, key, GetSource("ShadowDepth.hlsl"), null, instanced: false, createLayout: true);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetOutlineMaskMesh(RenderDevice device, bool instanced = false)
    {
        var key = instanced ? "OutlineMaskMesh|I" : "OutlineMaskMesh";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pipeline = Compile(device, key, GetSource("OutlineMaskMesh.hlsl"), instanced ? InstancedDefine : null, instanced, createLayout: true);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetOutline(RenderDevice device)
    {
        const string key = "Outline";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pipeline = Compile(device, key, GetSource("Outline.hlsl"), null, instanced: false, createLayout: false);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetOcclusionProbe(RenderDevice device)
    {
        const string key = "OcclusionProbe";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pipeline = Compile(device, key, GetSource("OcclusionProbe.hlsl"), null, instanced: false, createLayout: true);
        cache[key] = pipeline;
        return pipeline;
    }

    public ShaderPipeline? GetGazeProbe(RenderDevice device)
    {
        const string key = "GazeProbe";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pipeline = Compile(device, key, GetSource("GazeProbe.hlsl"), null, instanced: false, createLayout: true);
        cache[key] = pipeline;
        return pipeline;
    }

    // World Y, MAX-blended.
    public ShaderPipeline? GetWorldHeight(RenderDevice device)
    {
        const string key = "WorldHeight";
        if (cache.TryGetValue(key, out var cached))
            return cached;

        var pipeline = Compile(device, key, GetSource("WorldHeight.hlsl"), null, instanced: false, createLayout: true);
        cache[key] = pipeline;
        return pipeline;
    }

    // Any thread. The source may include "Common.hlsli". Without a device the source is validated and built on first use.
    public bool RegisterCustom(RenderDevice? device, string name, string hlslSource, bool instancing)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(hlslSource))
            return false;

        var entry = new CustomPipeline { Source = hlslSource, Instancing = instancing };
        bool compiled;
        try
        {
            if (device != null)
            {
                entry.Plain = Compile(device, $"custom:{name}", hlslSource, null, instanced: false, createLayout: true);
                entry.PlainBuilt = true;
                compiled = entry.Plain != null;
            }
            else
            {
                compiled = Validate($"custom:{name}", hlslSource);
            }
        }
        catch (Exception ex)
        {
            NoireLogger.LogError<ShaderLibrary>(ex, $"Pipeline 'custom:{name}' failed to build.", "[Draw3D] ");
            compiled = false;
        }

        // A failed registration stays as a dead entry so the draw path neither recompiles nor logs per frame.
        if (!compiled)
        {
            entry.Source = null;
            entry.PlainBuilt = true;
        }

        CustomPipeline? replaced;
        ShaderPipeline? replacedGameLit, replacedGameLitInstanced;
        lock (customLock)
        {
            custom.Remove(name, out replaced);
            custom[name] = entry;
            gameLitCustom.Remove(GameLitKey(name, false), out replacedGameLit);
            gameLitCustom.Remove(GameLitKey(name, true), out replacedGameLitInstanced);
        }

        // A frame in progress may still hold the replaced pipelines.
        if (replaced is { Plain: not null } or { Instanced: not null } || replacedGameLit != null || replacedGameLitInstanced != null)
        {
            NoireDraw3D.EnqueueRelease(() =>
            {
                replaced?.Plain?.Dispose();
                replaced?.Instanced?.Dispose();
                replacedGameLit?.Dispose();
                replacedGameLitInstanced?.Dispose();
            });
        }

        return compiled;
    }

    public bool SupportsInstancing(string name)
    {
        lock (customLock)
            return custom.TryGetValue(name, out var entry) && entry.Instancing && entry.Source != null;
    }

    public ShaderPipeline? GetCustom(RenderDevice device, string name, bool instanced = false)
    {
        lock (customLock)
        {
            if (!custom.TryGetValue(name, out var entry))
            {
                NoireLogger.LogError<ShaderLibrary>($"Material references unregistered custom pipeline '{name}'.", "[Draw3D] ");
                custom[name] = new CustomPipeline { PlainBuilt = true };
                return null;
            }

            if (entry.Source == null)
                return null;

            instanced &= entry.Instancing;
            if (instanced ? entry.InstancedBuilt : entry.PlainBuilt)
                return instanced ? entry.Instanced : entry.Plain;

            ShaderPipeline? pipeline = null;
            try
            {
                pipeline = instanced
                    ? Compile(device, $"custom:{name}|I", entry.Source, InstancedDefine, instanced: true, createLayout: true)
                    : Compile(device, $"custom:{name}", entry.Source, null, instanced: false, createLayout: true);
            }
            catch (Exception ex)
            {
                NoireLogger.LogError<ShaderLibrary>(ex, $"Pipeline 'custom:{name}' failed to build.", "[Draw3D] ");
            }

            if (instanced)
            {
                entry.Instanced = pipeline;
                entry.InstancedBuilt = true;
            }
            else
            {
                entry.Plain = pipeline;
                entry.PlainBuilt = true;
            }

            return pipeline;
        }
    }

    // The source reads GameLitColor under GAME_LIT. Null when it does not compile with it.
    public ShaderPipeline? GetCustomGameLit(RenderDevice device, string name, bool instanced = false)
    {
        lock (customLock)
        {
            if (!custom.TryGetValue(name, out var entry) || entry.Source == null)
                return null;

            instanced &= entry.Instancing;
            var key = GameLitKey(name, instanced);
            if (gameLitCustom.TryGetValue(key, out var cached))
                return cached;

            ShaderPipeline? pipeline = null;
            try
            {
                var defines = instanced ? new[] { ("INSTANCED", "1"), ("GAME_LIT", "1") } : new[] { ("GAME_LIT", "1") };
                pipeline = Compile(device, key, entry.Source, defines, instanced, createLayout: true);
            }
            catch (Exception ex)
            {
                NoireLogger.LogError<ShaderLibrary>(ex, $"Pipeline '{key}' failed to build.", "[Draw3D] ");
            }

            gameLitCustom[key] = pipeline;
            return pipeline;
        }
    }

    private static string GameLitKey(string name, bool instanced) => instanced ? $"custom:{name}|GI" : $"custom:{name}|G";

    private bool Validate(string name, string source)
    {
        source = ResolveIncludes(source, 0);

        if (!ShaderCompiler.TryCompile(name, source, "vs", "vs_5_0", null, out var vsBlob, out var vsError))
        {
            NoireLogger.LogError<ShaderLibrary>($"Pipeline '{name}' vertex shader failed to compile:\n{vsError}", "[Draw3D] ");
            return false;
        }

        using (vsBlob)
        {
            if (!ShaderCompiler.TryCompile(name, source, "ps", "ps_5_0", null, out var psBlob, out var psError))
            {
                NoireLogger.LogError<ShaderLibrary>($"Pipeline '{name}' pixel shader failed to compile:\n{psError}", "[Draw3D] ");
                return false;
            }

            psBlob.Dispose();
            return true;
        }
    }

    private string GetSource(string file)
        => ResolveIncludes(embedded.TryGetValue(file, out var text) ? text : throw new InvalidOperationException($"Draw3D: embedded shader '{file}' not found."), 0);

    private string ResolveIncludes(string source, int depth)
        => ShaderCompiler.ExpandIncludes(source, embedded, depth);

    private ShaderPipeline? Compile(RenderDevice device, string name, string source, IReadOnlyList<(string, string)>? defines, bool instanced, bool createLayout,
        bool positionOnly = false)
    {
        var timing = CameraStartupAttempt.TryObserveShader(name).GetValueOrDefault();
        source = ResolveIncludes(source, 0);
        if (ShaderBytecodeRegistration.Resolve(name, source, defines, instanced, createLayout, positionOnly) is { } pair)
        {
            fixed (byte* vs = pair.Vertex.Span)
            fixed (byte* ps = pair.Pixel.Span)
            {
                timing.BeginBakedObjects();
                var baked = CreatePipeline(device, name, 0, vs, (nuint)pair.Vertex.Length, ps, (nuint)pair.Pixel.Length,
                    instanced, createLayout, positionOnly, out _);
                if (baked != null)
                {
                    baked.Id = (byte)Interlocked.Increment(ref nextId);
                    timing.Finish(success: true);
                    return baked;
                }

                timing.ResetBakedObjects();
            }
        }
        timing.BeginVertex();
        if (!ShaderCompiler.TryCompile(name, source, ShaderCompiler.VertexEntry, ShaderCompiler.VertexProfile, defines, out var vsBlob, out var vsError))
        {
            timing.Finish(success: false);
            NoireLogger.LogError<ShaderLibrary>($"Pipeline '{name}' vertex shader failed to compile:\n{vsError}", "[Draw3D] ");
            return null;
        }

        timing.BeginPixel();
        using (vsBlob)
        {
            if (!ShaderCompiler.TryCompile(name, source, ShaderCompiler.PixelEntry, ShaderCompiler.PixelProfile, defines, out var psBlob, out var psError))
            {
                timing.Finish(success: false);
                NoireLogger.LogError<ShaderLibrary>($"Pipeline '{name}' pixel shader failed to compile:\n{psError}", "[Draw3D] ");
                return null;
            }

            timing.BeginObjects();
            using (psBlob)
            {
                var pipeline = CreatePipeline(device, name, (byte)Interlocked.Increment(ref nextId),
                    vsBlob.Get()->GetBufferPointer(), vsBlob.Get()->GetBufferSize(),
                    psBlob.Get()->GetBufferPointer(), psBlob.Get()->GetBufferSize(),
                    instanced, createLayout, positionOnly, out var error);
                timing.Finish(success: pipeline != null);
                if (pipeline == null)
                    NoireLogger.LogError<ShaderLibrary>($"Pipeline '{name}': {error}.", "[Draw3D] ");

                return pipeline;
            }
        }
    }

    private static ShaderPipeline? CreatePipeline(RenderDevice device, string name, byte id, void* vs, nuint vsBytes, void* ps, nuint psBytes,
        bool instanced, bool createLayout, bool positionOnly, out string? error)
    {
        var pipeline = new ShaderPipeline { Id = id, Name = name, Instanced = instanced };
        if (device.Device->CreateVertexShader(vs, vsBytes, null, pipeline.VsPtr.GetAddressOf()) < 0
            || device.Device->CreatePixelShader(ps, psBytes, null, pipeline.PsPtr.GetAddressOf()) < 0)
            error = "shader object creation failed";
        else if (createLayout && !ShaderInputLayout.TryCreate(device.Device, vs, vsBytes, instanced, positionOnly, pipeline.LayoutPtr.GetAddressOf()))
            error = "input layout creation failed";
        else
        {
            error = null;
            return pipeline;
        }

        pipeline.Dispose();
        return null;
    }

    public void Dispose()
    {
        foreach (var pipeline in cache.Values)
            pipeline?.Dispose();
        cache.Clear();

        lock (customLock)
        {
            foreach (var entry in custom.Values)
            {
                entry.Plain?.Dispose();
                entry.Instanced?.Dispose();
            }

            custom.Clear();

            foreach (var pipeline in gameLitCustom.Values)
                pipeline?.Dispose();
            gameLitCustom.Clear();
        }
    }
}
