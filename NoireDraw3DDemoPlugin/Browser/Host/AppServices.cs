using System.IO;
using System.Reflection;
using NoireDraw3DDemoPlugin.Browser.Host.Shields;

namespace NoireDraw3DDemoPlugin.Browser.Host;

// What every surface of the app draws on, created once per host.
internal sealed class AppServices
{
    public AppServices(BraveShields shields, BrowserStore store, Downloads downloads, UserScripts scripts, ChromeExtensions extensions)
    {
        Shields = shields;
        Store = store;
        Downloads = downloads;
        Scripts = scripts;
        Extensions = extensions;
        WebStoreScript = Embedded("webstore.js");
    }

    public BraveShields Shields { get; }

    public BrowserStore Store { get; }

    public Downloads Downloads { get; }

    public UserScripts Scripts { get; }

    public ChromeExtensions Extensions { get; }

    // The install button on Chrome Web Store detail pages.
    public string WebStoreScript { get; }

    private static string Embedded(string file)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"NoireDraw3DDemoPlugin.Browser.Host.Chrome.{file}");
        if (stream == null)
            return string.Empty;

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
