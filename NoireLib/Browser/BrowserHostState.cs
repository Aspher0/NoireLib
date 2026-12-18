namespace NoireLib.Browser;

/// <summary>Where the browser host process stands.</summary>
public enum BrowserHostState
{
    /// <summary>Not started. It starts with the first surface.</summary>
    Stopped = 0,

    /// <summary>The host binaries are not where <see cref="NoireBrowser.HostDirectory"/> points and no runtime source is set.</summary>
    Missing = 1,

    /// <summary>The runtime is being downloaded and unpacked.</summary>
    Downloading = 2,

    /// <summary>Started, waiting for the pipe.</summary>
    Starting = 3,

    /// <summary>Connected and answering.</summary>
    Running = 4,

    /// <summary>Exited or stopped answering. Surfaces are recreated when it restarts.</summary>
    Crashed = 5,
}
