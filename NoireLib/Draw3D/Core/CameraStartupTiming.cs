using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;

namespace NoireLib.Draw3D.Core;

internal enum CameraStartupPhase : byte
{
    Prepare,
    Targets,
    Views,
    Collect,
    ReplayOpaque,
    ReplayTranslucent,
    ReplayDecals,
    Scene,
    Composite,
    Count,
}

internal enum CameraStartupPipeline : byte
{
    Geometry,
    Composite,
    Temporal,
    Outline,
    GameLight,
    Custom,
}

internal readonly record struct CameraStartupShader(CameraStartupPhase Phase, CameraStartupPipeline Pipeline,
    string? BuiltInVariant, long Includes, long Vertex, long Pixel, long Create, bool Success, bool UsedBakedBytecode = false);

internal readonly record struct CameraStartupSample(long Present, CameraTracePath Path, bool Submitted, bool OnDisplayedTarget,
    long[] PhaseTicks, CameraStartupShader[] Shaders)
{
    public int ShaderCount => Shaders.Length;
}

// Attempts belong to one render thread. A boundary publishes an immutable prefix to readers.
internal sealed class CameraStartupTiming
{
    private const int MaxAttempts = 4;
    private const int MaxDisplayed = 2;
    internal const int MaxShaders = 16;

    private readonly CameraStartupAttempt[] attempts = new CameraStartupAttempt[MaxAttempts];
    private int started;
    private int published;
    private int displayed;
    private int shaderStarts;

    public CameraStartupTiming()
    {
        for (var i = 0; i < attempts.Length; i++)
            attempts[i] = new CameraStartupAttempt(this);
    }

    public CameraStartupAttempt? Begin(long present, long tick, CameraTracePath path)
    {
        if (started >= MaxAttempts || displayed >= MaxDisplayed)
            return null;

        var attempt = attempts[started++];
        attempt.Begin(present, tick, path);
        return attempt;
    }

    public bool CanObserveShader => shaderStarts < MaxShaders;

    public bool TryReserveShader()
    {
        if (!CanObserveShader)
            return false;

        shaderStarts++;
        return true;
    }

    public void Complete(long present, CameraStartupAttempt? submitted, bool onDisplayedTarget)
    {
        var next = published;
        if (next == started)
            return;

        while (next < started && attempts[next].Present <= present)
        {
            var a = attempts[next++];
            a.Confirm(onDisplayedTarget && a.Present == present && (ReferenceEquals(a, submitted)));
            if (a.OnDisplayedTarget)
                displayed++;
        }

        Volatile.Write(ref published, next);
    }

    private int PublishedThrough(long present)
    {
        var count = Volatile.Read(ref published);
        while (count > 0 && attempts[count - 1].Present > present)
            count--;

        return count;
    }

    public CameraStartupSample[] Snapshot(long throughPresent)
    {
        var count = PublishedThrough(throughPresent);
        if (count == 0)
            return Array.Empty<CameraStartupSample>();

        var result = new CameraStartupSample[count];
        for (var i = 0; i < count; i++)
            result[i] = attempts[i].Snapshot();

        return result;
    }

    public void AppendReport(StringBuilder text, double toMs, long throughPresent)
    {
        var count = PublishedThrough(throughPresent);
        if (count == 0)
            return;

        text.Append("\n# StartupCpu: render-thread elapsed ms; unsubmitted attempts contain only completed phases.\n");
        text.Append("# ColdShader: first 16 compile calls; these times are included in the phase totals.\n");
        text.Append("# StartupCpu,present,path,submitted,onDisplayedTarget,Prepare,Targets,Views,Collect,ReplayOpaque,ReplayTranslucent,ReplayDecals,Scene,Composite\n");
        for (var i = 0; i < count; i++)
        {
            var a = attempts[i];
            text.Append(CultureInfo.InvariantCulture, $"# StartupCpu,{a.Present},{a.Path},{(a.Submitted ? 1 : 0)},{(a.OnDisplayedTarget ? 1 : 0)}");
            foreach (var ticks in a.PhaseTicks)
                text.Append(CultureInfo.InvariantCulture, $",{ticks * toMs:F2}");

            text.Append('\n');
        }

        text.Append("# ColdShader,present,path,phase,pipeline,builtInVariant,compileIncludeTailMs,vertexMs,pixelMs,createMs,succeeded,usedBakedBytecode\n");
        for (var i = 0; i < count; i++)
        {
            var a = attempts[i];
            foreach (var shader in a.Shaders)
            {
                text.Append(CultureInfo.InvariantCulture,
                    $"# ColdShader,{a.Present},{a.Path},{shader.Phase},{shader.Pipeline},{shader.BuiltInVariant},{shader.Includes * toMs:F2},{shader.Vertex * toMs:F2},{shader.Pixel * toMs:F2},{shader.Create * toMs:F2},{(shader.Success ? 1 : 0)},{(shader.UsedBakedBytecode ? 1 : 0)}\n");
            }
        }
    }
}

internal sealed class CameraStartupAttempt(CameraStartupTiming owner)
{
    [ThreadStatic]
    internal static CameraStartupAttempt? Active;

    private readonly CameraStartupTiming trace = owner;
    private readonly long[] ticks = new long[(int)CameraStartupPhase.Count];
    private readonly CameraStartupShader[] shaders = new CameraStartupShader[CameraStartupTiming.MaxShaders];
    private int shaderCount;
    private long phaseStart;
    private CameraStartupPhase phase;

    public long Present { get; private set; }
    public CameraTracePath Path { get; private set; }
    public bool Submitted { get; private set; }
    public bool OnDisplayedTarget { get; private set; }
    public ReadOnlySpan<long> PhaseTicks => ticks;
    public ReadOnlySpan<CameraStartupShader> Shaders => shaders.AsSpan(0, shaderCount);

    public static bool ObservesShader => Active?.trace.CanObserveShader == true;

    public void Begin(long present, long tick, CameraTracePath path)
    {
        Present = present;
        Path = path;
        phaseStart = tick;
        phase = CameraStartupPhase.Prepare;
    }

    public void Advance(CameraStartupPhase next) => Advance(next, Stopwatch.GetTimestamp());

    public void Advance(CameraStartupPhase next, long now)
    {
        ticks[(int)phase] += now - phaseStart;
        phaseStart = now;
        phase = next;
    }

    public void Finish(long tick)
    {
        ticks[(int)phase] += tick - phaseStart;
        Submitted = true;
    }

    public void Confirm(bool onDisplayedTarget) => OnDisplayedTarget = Submitted && onDisplayedTarget;

    public CameraStartupSample Snapshot() => new(Present, Path, Submitted, OnDisplayedTarget, PhaseTicks.ToArray(), Shaders.ToArray());

    public static CameraColdShaderMeasurement? TryObserveShader(string name)
    {
        var a = Active;
        if (a == null || !a.trace.TryReserveShader())
            return null;

        var key = name switch
        {
            "Composite" => CameraStartupPipeline.Composite,
            "TemporalResolve" => CameraStartupPipeline.Temporal,
            _ when name.StartsWith("custom:", StringComparison.Ordinal) => CameraStartupPipeline.Custom,
            _ when name.StartsWith("Outline", StringComparison.Ordinal) => CameraStartupPipeline.Outline,
            _ when name.StartsWith("Game", StringComparison.Ordinal) || name.StartsWith("GroundDecal_", StringComparison.Ordinal) => CameraStartupPipeline.GameLight,
            _ => CameraStartupPipeline.Geometry,
        };
        return new CameraColdShaderMeasurement(a, a.phase, key, BuiltInVariant(name), Stopwatch.GetTimestamp());
    }

    internal static string? BuiltInVariant(string name)
    {
        if (name is "Composite" or "TemporalResolve" or "LightShadowDepth" or "LightVolume" or "GameLitCoverage" or "GameGBuffer"
            or "GameGBuffer_T" or "GameGBuffer_M" or "GameGBuffer_T_M" or "GameGBuffer_Gltf" or "GroundDecal_Replay"
            or "GroundDecal_Replay_T" or "GroundDecal_GBuffer" or "GroundDecal_GBuffer_T" or "ShadowDepth" or "OutlineMaskMesh"
            or "OutlineMaskMesh|I" or "Outline" or "OcclusionProbe" or "GazeProbe" or "WorldHeight" or "Lit|Injected" or "Lit|Injected|G")
            return name;

        // The standard key contains only the domain and four fixed flag slots.
        var separator = name.IndexOf('|');
        if (separator <= 0 || name.Length - separator != 8 || name.AsSpan(0, separator) is not ("Lit" or "Unlit" or "GroundDecal"))
            return null;

        var flags = name.AsSpan(separator);
        return (flags[2] == '|' && flags[4] == '|' && flags[6] == '|'
                && flags[1] is 'T' or '-' && flags[3] is 'I' or '-' && flags[5] is 'O' or '-' && flags[7] is 'G' or '-')
            ? name : null;
    }

    internal void AddShader(in CameraStartupShader shader) => shaders[shaderCount++] = shader;
}

internal readonly struct CameraStartupShaderScope : IDisposable
{
    private readonly CameraStartupAttempt? previous;
    private readonly bool enabled;

    public CameraStartupShaderScope(CameraStartupAttempt? attempt)
    {
        previous = null;
        enabled = attempt != null;
        if (enabled)
        {
            previous = CameraStartupAttempt.Active;
            CameraStartupAttempt.Active = attempt;
        }
    }

    public void Dispose()
    {
        if (enabled)
            CameraStartupAttempt.Active = previous;
    }
}

internal struct CameraColdShaderMeasurement(CameraStartupAttempt attempt, CameraStartupPhase phase,
    CameraStartupPipeline pipeline, string? builtInVariant, long started)
{
    private readonly CameraStartupAttempt? owner = attempt;
    private long vertex;
    private long pixel;
    private long create;
    private bool usedBakedBytecode;

    public void BeginVertex()
    {
        if (owner != null)
            vertex = Stopwatch.GetTimestamp();
    }

    public void BeginPixel()
    {
        if (owner != null)
            pixel = Stopwatch.GetTimestamp();
    }

    public void ResetBakedObjects()
    {
        vertex = pixel = create = 0;
        usedBakedBytecode = false;
    }

    public void BeginBakedObjects()
    {
        if (owner != null)
        {
            vertex = pixel = create = Stopwatch.GetTimestamp();
            usedBakedBytecode = true;
        }
    }

    public void BeginObjects()
    {
        if (owner != null)
            create = Stopwatch.GetTimestamp();
    }

    public void Finish(bool success)
    {
        if (owner == null)
            return;

        var now = Stopwatch.GetTimestamp();
        owner.AddShader(new CameraStartupShader(phase, pipeline, builtInVariant, (vertex != 0 ? vertex : now) - started,
            vertex == 0 ? 0 : (pixel != 0 ? pixel : now) - vertex, pixel == 0 ? 0 : (create != 0 ? create : now) - pixel,
            create == 0 ? 0 : now - create, success, usedBakedBytecode));
    }
}
