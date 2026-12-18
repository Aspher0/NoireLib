using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using NoireDraw3DDemoPlugin.Remote;
using NoireDraw3DDemoPlugin.Windows;
using NoireLib;
using NoireLib.Draw3D;
using NoireLib.Remote;

namespace NoireDraw3DDemoPlugin;

/// <summary>Demo plugin exercising the public NoireLib Draw3D API.</summary>
public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;

    private const string CommandName = "/d3d";

    private readonly WindowSystem windowSystem = new("NoireDraw3DDemoPlugin");
    private readonly DemoWindow demoWindow;
    private readonly Draw3DDemoRemote remote;
    private readonly NoireRemotePublication publication;

#if NOIRE_DRAW3D_DEMO_SHADER_PACK
    private readonly Shaders.DemoShaderPackRuntime? shaderPack;
#endif

    public Plugin()
    {
        Draw3DDemoRemote.Configure(NoireRemote.Options);
        NoireLibMain.Initialize(PluginInterface, this);

        NoireDraw3D.EnableDiagnosticsCommand();
        NoireDraw3D.LightShadowRule = DemoConfig.Instance.LightShadowRule;

        demoWindow = new DemoWindow();
        remote = new Draw3DDemoRemote(demoWindow.GetRemoteSnapshot, StartCapture, NoireDraw3D.Diagnostics.GetCameraFrameTrace);
        demoWindow.SetRemote(remote);
        publication = NoireRemote.Publish(remote, Draw3DDemoRemote.Endpoint);
        windowSystem.AddWindow(demoWindow);

        NoireService.CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open the NoireLib Draw3D demo window.",
        });

        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi += OpenUi;
        PluginInterface.UiBuilder.OpenConfigUi += OpenUi;
#if NOIRE_DRAW3D_DEMO_SHADER_PACK
        if (NoireService.IsInitialized())
            shaderPack = Shaders.DemoShaderPackRuntime.TryStart();
#endif
    }

    public void Dispose()
    {
#if NOIRE_DRAW3D_DEMO_SHADER_PACK
        shaderPack?.Dispose();
#endif
        publication.Dispose();
        NoireRemote.Stop();
        remote.Dispose();

        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenMainUi -= OpenUi;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenUi;

        windowSystem.RemoveAllWindows();

        NoireService.CommandManager.RemoveHandler(CommandName);

        demoWindow.Dispose();
        NoireLibMain.Dispose();
    }

    private static bool StartCapture(Draw3DDemoCapture capture, System.Action<string?> complete, System.Threading.CancellationToken cancellationToken)
        => capture switch
        {
            Draw3DDemoCapture.ShadowProbe => NoireDraw3D.Diagnostics.TryCaptureShadowReport(complete, cancellationToken),
            Draw3DDemoCapture.RtLog => NoireDraw3D.Diagnostics.TryCaptureBindReport(complete, cancellationToken),
            Draw3DDemoCapture.GameLight => NoireDraw3D.Diagnostics.TryCaptureGameLightingReport(complete, cancellationToken),
            _ => false,
        };

    private void OnCommand(string command, string args) => demoWindow.Toggle();

    private void OpenUi() => demoWindow.IsOpen = true;
}
