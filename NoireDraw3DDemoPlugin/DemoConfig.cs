using NoireLib.Configuration;
using NoireLib.Draw3D.Enums;

namespace NoireDraw3DDemoPlugin;

/// <summary>The demo's settings that outlive a reload.</summary>
[AutoSave]
public class DemoConfig : NoireConfigBase<DemoConfig>
{
    public override int Version { get; set; } = 1;

    public override string GetConfigFileName() => "Draw3DDemo";

    /// <summary>Which Draw3D lights keep their shadow, applied to <c>NoireDraw3D.LightShadowRule</c>.</summary>
    public LightShadowRule LightShadowRule { get; set; } = LightShadowRule.EveryLight;
}
