using NoireLib.Browser;
using NoireLib.Draw3D;
using NoireLib.Draw3D.Interaction;
using NoireLib.Draw3D.Interaction.Gizmo;
using NoireLib.Draw3D.Scene;
using System.IO;
using System.Numerics;

namespace NoireDraw3DDemoPlugin.Browser;

// The NoireBrowser host ships next to the plugin, in NoireBrowser/, built from Browser/Host. Every window this demo
// opens runs it instead of NoireLib's plain one-page host, in a scene of its own whose editor shows the gizmo on the
// window a title bar click selects.
internal static class BrowserApp
{
    public const string Folder = "NoireBrowser";
    public const string Executable = "NoireBrowser.exe";

    // The app messages the host understands (Browser/Host/AppMessages.cs names the same strings).
    public const string NewTabMessage = "newtab";
    public const string StatsMessage = "stats";

    private static Scene3D? scene;
    private static SceneEditor? editor;

    public static void Configure()
    {
        NoireBrowser.HostDirectory = Path.Combine(Plugin.PluginInterface.AssemblyLocation.DirectoryName ?? string.Empty, Folder);
        NoireBrowser.HostExecutable = Executable;
    }

    public static Scene3D Scene
    {
        get
        {
            if (scene is { IsDisposed: false })
                return scene;

            scene = NoireDraw3D.CreateScene("NoireBrowser");
            editor = scene.CreateEditor(GizmoOp.Translate | GizmoOp.Rotate);
            editor.SelectionOutline = new Vector4(0.54f, 0.71f, 0.97f, 1f);
            editor.Gizmo.Space = GizmoSpace.Local;
            return scene;
        }
    }

    public static SceneEditor? Editor => editor is { IsDisposed: false } ? editor : null;

    public static void Release()
    {
        scene?.Dispose();
        scene = null;
        editor = null;
    }
}
