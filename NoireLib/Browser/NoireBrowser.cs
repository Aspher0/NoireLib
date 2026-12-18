using Dalamud.Plugin.Services;
using NoireLib.Browser.Internal;
using System;
using System.Collections.Generic;
using System.IO;

namespace NoireLib.Browser;

/// <summary>Web pages on screens in the world, drawn by Draw3D and driven by the game cursor and keyboard.</summary>
public static class NoireBrowser
{
    private const string DisposeKey = "NoireLib.Browser.NoireBrowser";
    private const string DefaultHostExecutable = "NoireLib.BrowserHost.exe";
    private const string HostFolder = "BrowserHost";
    private static readonly TimeSpan IdleStop = TimeSpan.FromSeconds(60);

    private static readonly object Sync = new();
    private static readonly List<BrowserSurface> Alive = new();
    private static BrowserHostClient? client;
    private static int nextId = 1;
    private static bool hooked;
    private static bool pinned;
    private static DateTime idleSince;

    /// <summary>
    /// Gets or sets the directory holding the host and Chromium, or null (the default) for <c>BrowserHost</c> next to
    /// the plugin, then a runtime downloaded from <see cref="RuntimeSource"/>. Set before the first surface.
    /// </summary>
    public static string? HostDirectory { get; set; }

    /// <summary>Gets or sets the host's file name, <c>NoireLib.BrowserHost.exe</c> by default; a host built on it with its own app has its own. Set before the first surface.</summary>
    public static string HostExecutable { get; set; } = DefaultHostExecutable;

    /// <summary>Gets or sets where the host is downloaded from when it is not next to the plugin, or null for no download.</summary>
    public static BrowserRuntimeSource? RuntimeSource { get; set; }

    /// <summary>Gets or sets whether the host stays alive for a minute after the last surface closes (default true).</summary>
    public static bool KeepHostAlive { get; set; } = true;

    /// <summary>Where the host process stands.</summary>
    public static BrowserHostState HostState => client?.State ?? (IsAvailable ? BrowserHostState.Stopped : BrowserHostState.Missing);

    /// <summary>The Chromium version the host reported, empty until it is running.</summary>
    public static string ChromiumVersion => client?.ChromiumVersion ?? string.Empty;

    /// <summary>Whether the host binaries are found.</summary>
    public static bool IsAvailable => ResolveExecutable() != null;

    /// <summary>Raised on the framework thread when the host starts, connects, crashes or stops.</summary>
    public static event Action<BrowserHostState>? HostStateChanged;

    /// <summary>The surfaces alive, in creation order.</summary>
    public static IReadOnlyList<BrowserSurface> Surfaces
    {
        get => SurfacesSnapshot();
    }

    /// <summary>
    /// Gets or sets whether the host runs while no screen exists (default false), so the first screen opens at once
    /// instead of waiting for Chromium to start. Setting it starts the host; clearing it lets the host stop as when the
    /// last screen closes.
    /// </summary>
    public static bool KeepWarm
    {
        get => pinned;
        set
        {
            if (!value)
            {
                lock (Sync)
                {
                    pinned = false;
                    if (Alive.Count == 0)
                        idleSince = DateTime.UtcNow;
                }

                return;
            }

            if (!NoireService.IsInitialized())
                throw new InvalidOperationException("NoireLib is not initialized.");

            lock (Sync)
            {
                pinned = true;
                EnsureClient();
            }

            BrowserPointer.Ensure();
            if (!client!.IsReady)
                client.Start();
        }
    }

    /// <summary>Creates a screen showing a page. The host starts with the first one.</summary>
    /// <param name="options">Where, how large, and what page.</param>
    /// <returns>The surface. Dispose it to remove the screen.</returns>
    public static BrowserSurface Create(BrowserOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!NoireService.IsInitialized())
            throw new InvalidOperationException("NoireLib is not initialized.");

        BrowserSurface surface;
        lock (Sync)
        {
            EnsureClient();
            surface = new BrowserSurface(nextId++, options, client!);
            Alive.Add(surface);
        }

        BrowserPointer.Ensure();
        if (client!.IsReady)
            client.Send(w => surface.CreateCommand().Write(w));
        else
            client.Start();

        return surface;
    }

    internal static void Remove(BrowserSurface surface)
    {
        lock (Sync)
        {
            Alive.Remove(surface);
            if (Alive.Count == 0)
                idleSince = DateTime.UtcNow;
        }
    }

    private static IReadOnlyList<BrowserSurface> SurfacesSnapshot()
    {
        lock (Sync)
            return Alive.ToArray();
    }

    private static void EnsureClient()
    {
        if (client != null)
            return;

        var executable = ResolveExecutable() ?? Path.Combine(DefaultHostDirectory(), HostExecutable);
        var data = Path.Combine(NoireService.PluginInterface.GetPluginConfigDirectory(), "NoireBrowser");
        client = new BrowserHostClient(executable, data, SurfacesSnapshot, static () => pinned || SurfacesSnapshot().Count > 0);
        client.StateChanged += state => HostStateChanged?.Invoke(state);

        if (!hooked)
        {
            hooked = true;
            NoireService.Framework.Update += OnUpdate;
            if (!NoireLibMain.IsRegisteredOnDispose(DisposeKey))
                NoireLibMain.RegisterOnDispose(DisposeKey, Cleanup);
        }
    }

    private static string DefaultHostDirectory()
        => Path.Combine(NoireService.PluginInterface.AssemblyLocation.DirectoryName ?? string.Empty, HostFolder);

    private static string? ResolveExecutable()
    {
        if (!NoireService.IsInitialized())
            return null;

        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(HostDirectory))
            candidates.Add(Path.Combine(HostDirectory, HostExecutable));
        candidates.Add(Path.Combine(DefaultHostDirectory(), HostExecutable));
        if (RuntimeSource is { } source)
            candidates.Add(Path.Combine(BrowserRuntime.Directory(source), HostExecutable));

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private static void OnUpdate(IFramework framework)
    {
        var current = client;
        if (current == null)
            return;

        current.Tick();

        // A screen destroyed with its scene closes its page.
        foreach (var surface in SurfacesSnapshot())
        {
            if (surface.Node.Destroyed)
                surface.Dispose();
            else
                surface.UpdateStatus(BrowserRuntime.InProgress ? BrowserHostState.Downloading : current.State, BrowserRuntime.Progress);
        }

        if (current.State == BrowserHostState.Missing && RuntimeSource is { } source && !BrowserRuntime.InProgress)
        {
            BrowserRuntime.Download(source, () =>
            {
                if (ResolveExecutable() is { } exe)
                {
                    lock (Sync)
                    {
                        client?.Dispose();
                        client = null;
                        EnsureClient();
                    }

                    if (Alive.Count > 0)
                        client!.Start();
                }
            });
        }

        // A host with nothing to show is stopped after a while, unless asked to stay.
        if (!pinned && current.State == BrowserHostState.Running && Alive.Count == 0 && (!KeepHostAlive || DateTime.UtcNow - idleSince > IdleStop))
            current.Stop();
    }

    private static void Cleanup()
    {
        BrowserSurface[] surfaces;
        lock (Sync)
        {
            surfaces = Alive.ToArray();
            Alive.Clear();
        }

        foreach (var surface in surfaces)
            surface.Dispose();

        client?.Dispose();
        client = null;
        pinned = false;

        if (hooked && NoireService.IsInitialized())
            NoireService.Framework.Update -= OnUpdate;
        hooked = false;
        BrowserPointer.Cleanup();
    }
}
