using System.Collections.Generic;
using System.Text;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;

namespace NoireLib.Draw3D.Core;

// For a report: what the game does between its G-buffer bind and its first light, in order. Every bind, draw (pixel
// shader named by file, textures read), copy and clear, with each texture named once. The game's ambient occlusion is
// computed in that stretch, from its depth: the report says where it reads the depth and where it writes the result.
internal sealed unsafe partial class GameDrawCapture
{
    private const int MaxTimelineEntries = 400;

    internal enum GameWrite : byte
    {
        ClearTarget,
        ClearDepth,
        Copy,
        CopyRegion,
    }

    private bool timelineArmed;
    private bool timelineOpen;
    private int timelineStamp = -1;
    private readonly List<string> timeline = new();
    private readonly Dictionary<nint, int> timelineIds = new();
    private readonly List<nint> timelineResources = new();
    private Dictionary<nint, string>? shaderNames;

    // The next frame's stretch is logged.
    public void ArmTimeline() => timelineArmed = true;

    // Whether the frame the replay is about to read was logged.
    public bool TimelineReadyFor(bool afterFrameBoundary)
        => timelineStamp >= 0 && timelineStamp == StampFor(afterFrameBoundary) && !timelineOpen;

    // The log, then each texture it names. occlusion is the texture the composite reads as g_SamplerOcclusion.
    public List<string> TakeTimeline(nint occlusion)
    {
        var lines = new List<string>(timeline.Count + timelineResources.Count + 2) { "The game from its G-buffer bind to its first light (compute work is not seen):" };
        lines.AddRange(timeline);
        lines.Add("Textures:");
        for (var i = 0; i < timelineResources.Count; i++)
        {
            var resource = timelineResources[i];
            var tag = resource == gbufferDepth.Resource ? " = the scene depth"
                : resource == occlusion ? " = the occlusion the composite reads"
                : string.Empty;
            for (var t = 0; t < gbufferTargetCount && tag.Length == 0; t++)
            {
                if (resource == gbufferTargets[t].Resource)
                    tag = $" = G-buffer target {t}";
            }

            lines.Add($"  R{i}: {DescribeTexture(resource)}{tag}");
            ((IUnknown*)resource)->Release();
        }

        timeline.Clear();
        timelineIds.Clear();
        timelineResources.Clear();
        timelineStamp = -1;
        return lines;
    }

    private void OpenTimeline(uint numViews, nint ppRtvs, nint pDsv)
    {
        if (!timelineArmed)
            return;

        timelineArmed = false;
        ReleaseTimeline();
        timelineStamp = FrameStamp;
        timelineOpen = true;
        shaderNames ??= GameRenderSources.NamePixelShaders();
        LogBind("G-buffer bind", numViews, ppRtvs, pDsv);
    }

    private void LogBind(string what, uint numViews, nint ppRtvs, nint pDsv)
    {
        if (!timelineOpen || timeline.Count >= MaxTimelineEntries)
            return;

        var text = new StringBuilder($"  {what}:");
        var views = (ID3D11View**)ppRtvs;
        for (var i = 0; views != null && i < numViews; i++)
        {
            if (views[i] != null)
                text.Append($" rt{i}=R{TimelineId(ViewResource(views[i]))}");
        }

        if (pDsv != 0)
        {
            D3D11_DEPTH_STENCIL_VIEW_DESC desc;
            ((ID3D11DepthStencilView*)pDsv)->GetDesc(&desc);
            text.Append($" depth=R{TimelineId(ViewResource((ID3D11View*)pDsv))}{(desc.Flags != 0 ? " read-only" : string.Empty)}");
        }

        timeline.Add(text.ToString());
    }

    private void LogDraw(ID3D11DeviceContext* ctx, ID3D11PixelShader* ps, in DrawArgs args, bool lighting)
    {
        if (!timelineOpen)
            return;

        if (timeline.Count < MaxTimelineEntries)
        {
            var name = shaderNames != null && shaderNames.TryGetValue((nint)ps, out var known) ? known : $"unnamed ps 0x{(nint)ps:X}";
            var text = new StringBuilder($"  draw {name} ({args.Kind} {args.Count}x{args.Instances}) reads");
            var srvs = stackalloc ID3D11ShaderResourceView*[MaxResources];
            ctx->PSGetShaderResources(0, MaxResources, srvs);
            var any = false;
            for (var i = 0; i < MaxResources; i++)
            {
                if (srvs[i] == null)
                    continue;

                text.Append($" t{i}=R{TimelineId(ResourceOf(srvs[i]))}");
                srvs[i]->Release();
                any = true;
            }

            if (!any)
                text.Append(" nothing");
            timeline.Add(text.ToString());
        }

        // The first light ends the stretch.
        if (lighting)
            timelineOpen = false;
    }

    private void LogWrite(nint resource, GameWrite kind, nint source)
    {
        if (!timelineOpen || timeline.Count >= MaxTimelineEntries || resource == 0)
            return;

        timeline.Add(kind switch
        {
            GameWrite.ClearTarget => $"  clear R{TimelineId(resource)}",
            GameWrite.ClearDepth => $"  clear depth R{TimelineId(resource)}",
            GameWrite.CopyRegion => $"  copy part of R{TimelineId(source)} into R{TimelineId(resource)}",
            _ => $"  copy R{TimelineId(source)} into R{TimelineId(resource)}",
        });
    }

    private int TimelineId(nint resource)
    {
        if (resource == 0)
            return -1;

        if (timelineIds.TryGetValue(resource, out var id))
            return id;

        ((IUnknown*)resource)->AddRef();
        id = timelineResources.Count;
        timelineResources.Add(resource);
        timelineIds[resource] = id;
        return id;
    }

    private static string DescribeTexture(nint resource)
    {
        D3D11_RESOURCE_DIMENSION dimension;
        ((ID3D11Resource*)resource)->GetType(&dimension);
        if (dimension != D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_TEXTURE2D)
            return dimension.ToString().Replace("D3D11_RESOURCE_DIMENSION_", string.Empty);

        D3D11_TEXTURE2D_DESC desc;
        ((ID3D11Texture2D*)resource)->GetDesc(&desc);
        return $"{desc.Format.ToString().Replace("DXGI_FORMAT_", string.Empty)} {desc.Width}x{desc.Height}"
               + (desc.MipLevels > 1 ? $" {desc.MipLevels} mips" : string.Empty)
               + (desc.ArraySize > 1 ? $" x{desc.ArraySize}" : string.Empty);
    }

    private void ReleaseTimeline()
    {
        foreach (var resource in timelineResources)
            ((IUnknown*)resource)->Release();
        timeline.Clear();
        timelineIds.Clear();
        timelineResources.Clear();
        timelineOpen = false;
        timelineStamp = -1;
    }
}
