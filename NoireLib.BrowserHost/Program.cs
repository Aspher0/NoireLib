namespace NoireLib.BrowserHost;

// NoireLib.BrowserHost.exe: one web page per surface, no app on top.
internal static class Program
{
    private static int Main(string[] args) => BrowserHostRuntime.Run(args);
}
