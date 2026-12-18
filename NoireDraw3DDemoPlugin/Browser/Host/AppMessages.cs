namespace NoireDraw3DDemoPlugin.Browser.Host;

// The app messages this host and the demo plugin exchange. The plugin side names the same strings.
internal static class AppMessages
{
    // Plugin to host: open a tab on the payload's address, or the new tab page.
    public const string NewTab = "newtab";

    // Host to plugin: {"tabs":n,"active":i,"blocked":n} for the active tab.
    public const string Stats = "stats";
}
