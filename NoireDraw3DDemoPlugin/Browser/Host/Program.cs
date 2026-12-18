using NoireLib.BrowserHost;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// NoireBrowser.exe: NoireLib's browser host running this app.
internal static class Program
{
    private static int Main(string[] args) => BrowserHostRuntime.Run(args, new NoireBrowserApp());
}
