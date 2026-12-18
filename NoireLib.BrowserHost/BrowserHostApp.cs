using System;
using CefSharp.OffScreen;

namespace NoireLib.BrowserHost;

/// <summary>
/// What a host built on NoireLib.BrowserHost adds to it: Chromium settings, its own services, and the surfaces it draws.
/// The default draws one page per surface. Pass an instance to <see cref="BrowserHostRuntime.Run"/>.
/// </summary>
public class BrowserHostApp : IDisposable
{
    /// <summary>Before Chromium starts: schemes, command-line switches, settings.</summary>
    public virtual void ConfigureCef(CefSettings settings, HostEnvironment environment)
    {
    }

    /// <summary>Once Chromium runs and the profile exists, before the first surface.</summary>
    public virtual void Start(HostEnvironment environment)
    {
    }

    /// <summary>A surface the plugin asked for. Called on the pipe thread.</summary>
    public virtual HostSurface CreateSurface(SurfaceSetup setup) => new PageSurface(setup);

    /// <summary>Before the self-test creates its surface: the place to wait for services and log what they hold.</summary>
    public virtual void PrepareSelfTest(HostEnvironment environment)
    {
    }

    /// <summary>After every surface is gone and Chromium has shut down.</summary>
    public virtual void Dispose()
    {
    }
}
