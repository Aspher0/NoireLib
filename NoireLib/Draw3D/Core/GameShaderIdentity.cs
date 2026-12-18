using System.Collections.Generic;

namespace NoireLib.Draw3D.Core;

// Which of the renderer's shader packages, and which variant, a bound pixel shader belongs to.
internal sealed class GameShaderIdentity
{
    // Indices into Render.ShaderManager's package table.
    public const byte BgComposite = 5;
    public const byte CreateViewPosition = 20;
    public const byte DirectionalShadow = 21;
    public const byte DirectionalLighting = 22;
    public const byte PointLighting = 23;
    public const byte SpotLighting = 24;
    public const byte PlaneLighting = 25;
    public const byte LineLighting = 26;
    public const byte ShadowMask = 28;

    // bg_composite's variant that lights the G-buffer, and the register of its g_SamplerOcclusion.
    public const ushort CompositeLitVariant = 0;
    public const int CompositeOcclusionSlot = 1;

    // The packages whose draws light a G-buffer. The replay keeps the order the game drew them in.
    public static readonly byte[] LightingPackages =
    [
        CreateViewPosition, DirectionalShadow, ShadowMask, DirectionalLighting, PointLighting,
        SpotLighting, PlaneLighting, LineLighting, BgComposite,
    ];

    // The post effects the replay re-issues after the composite, by the file the game loaded each from.
    internal static readonly (string File, GameDrawCapture.PostStage Stage)[] PostEffects =
    [
        ("Fog_GU", GameDrawCapture.PostStage.Fog),
        ("ToneMapping", GameDrawCapture.PostStage.ToneMap),
        ("ToneAdjust", GameDrawCapture.PostStage.ToneAdjust),
    ];

    // Frames between two looks for post effects not loaded yet.
    private const int PostRetryFrames = 60;

    internal readonly record struct Entry(byte Package, ushort Variant);

    internal readonly record struct PackageShaders(byte Package, IReadOnlyList<GameRenderSources.GamePixelShader> Shaders);

    private volatile Dictionary<nint, Entry> map = new();
    private readonly nint[] identities = new nint[LightingPackages.Length];
    private readonly List<GameRenderSources.GamePixelShader> scratch = new(1024);
    private volatile Dictionary<nint, GameDrawCapture.PostStage> posts = new();
    private readonly Dictionary<string, nint> postScratch = new(System.StringComparer.OrdinalIgnoreCase);
    private int postRetry;
    private int postShadersLoaded;

    public int Count => map.Count;

    public int PostCount => posts.Count;

    public bool TryGet(nint pixelShader, out Entry entry) => map.TryGetValue(pixelShader, out entry);

    public bool TryGetPost(nint pixelShader, out GameDrawCapture.PostStage stage) => posts.TryGetValue(pixelShader, out stage);

    // Which post effects were found, for the report.
    public string DescribePosts()
    {
        var found = new List<string>(PostEffects.Length);
        foreach (var (file, stage) in PostEffects)
        {
            foreach (var known in posts.Values)
            {
                if (known == stage)
                {
                    found.Add(file);
                    break;
                }
            }
        }

        var named = found.Count == 0 ? "none of ours named" : string.Join(", ", found);
        return $"{postShadersLoaded} post-effect pixel shaders loaded, {named}";
    }

    // Rebuilds when a package was loaded, unloaded or reloaded since the last call.
    public bool Refresh()
    {
        var changed = false;
        for (var i = 0; i < LightingPackages.Length; i++)
        {
            var identity = GameRenderSources.PackageIdentity(LightingPackages[i]);
            if (identity != identities[i])
            {
                identities[i] = identity;
                changed = true;
            }
        }

        if (changed || (posts.Count < PostEffects.Length && ++postRetry >= PostRetryFrames))
        {
            postRetry = 0;
            posts = BuildPosts();
        }

        if (!changed)
            return false;

        var packages = new List<PackageShaders>(LightingPackages.Length);
        foreach (var package in LightingPackages)
        {
            if (GameRenderSources.CollectPackagePixelShaders(package, scratch))
                packages.Add(new PackageShaders(package, scratch.ToArray()));
        }

        map = Build(packages);
        return true;
    }

    public void Reset()
    {
        map = new Dictionary<nint, Entry>();
        posts = new Dictionary<nint, GameDrawCapture.PostStage>();
        System.Array.Clear(identities);
    }

    private Dictionary<nint, GameDrawCapture.PostStage> BuildPosts()
    {
        GameRenderSources.CollectPostEffectPixelShaders(postScratch);
        postShadersLoaded = postScratch.Count;
        return BuildPosts(postScratch);
    }

    internal static Dictionary<nint, GameDrawCapture.PostStage> BuildPosts(IReadOnlyDictionary<string, nint> loaded)
    {
        var result = new Dictionary<nint, GameDrawCapture.PostStage>();
        foreach (var (file, stage) in PostEffects)
        {
            if (loaded.TryGetValue(file, out var shader) && shader != 0)
                result[shader] = stage;
        }

        return result;
    }

    // A null shader keeps its index so variants match the order of the blobs in the file.
    internal static Dictionary<nint, Entry> Build(IReadOnlyList<PackageShaders> packages)
    {
        var result = new Dictionary<nint, Entry>();
        foreach (var package in packages)
        {
            for (var i = 0; i < package.Shaders.Count; i++)
            {
                var shader = package.Shaders[i];
                if (shader.DirectXObject != 0)
                    result[shader.DirectXObject] = new Entry(package.Package, (ushort)i);
            }
        }

        return result;
    }
}
