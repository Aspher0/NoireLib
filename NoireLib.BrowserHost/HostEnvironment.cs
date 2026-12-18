using System;
using System.IO;
using System.Reflection;
using System.Threading;
using CefSharp;

namespace NoireLib.BrowserHost;

/// <summary>What every part of a host shares: its directory, language, device and browser profile.</summary>
public sealed class HostEnvironment
{
    private RequestContext? profile;

    internal HostEnvironment(string dataDirectory, string language, SharedDevice device)
    {
        DataDirectory = dataDirectory;
        Language = language;
        Device = device;
        SyncScript = Embedded("Scripts.sync.js");
    }

    /// <summary>The directory the plugin gave the host: profile, logs, and whatever the app keeps.</summary>
    public string DataDirectory { get; }

    /// <summary>The interface language, such as <c>fr-FR</c>.</summary>
    public string Language { get; }

    /// <summary>The device surfaces paint with.</summary>
    public SharedDevice Device { get; }

    /// <summary>Where the persistent profile lives: cookies, cache, local storage.</summary>
    public string ProfilePath => Path.Combine(DataDirectory, "cef", "profile");

    /// <summary>The persistent profile every non-incognito page shares. Scheme handlers registered on the CEF settings do not reach it; register them here too.</summary>
    public RequestContext Profile => profile ?? throw new InvalidOperationException("The profile exists once Chromium is initialized.");

    /// <summary>The script that reports and replays sync events, run in every page while sync is on.</summary>
    public string SyncScript { get; }

    // After Cef.Initialize, before any surface. The context opens its files in the background; a browser created on it
    // before it is initialized may never be created, so the host waits for it.
    internal bool CreateProfile(TimeSpan timeout)
    {
        if (profile != null)
            return true;

        using var initialized = new ManualResetEventSlim(false);
        profile = new RequestContext(new RequestContextSettings { CachePath = ProfilePath, PersistSessionCookies = true }, new ProfileReady(initialized));
        return initialized.Wait(timeout);
    }

    private sealed class ProfileReady : IRequestContextHandler
    {
        private readonly ManualResetEventSlim initialized;

        public ProfileReady(ManualResetEventSlim initialized)
        {
            this.initialized = initialized;
        }

        public void OnRequestContextInitialized(IRequestContext requestContext)
        {
            try
            {
                initialized.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public IResourceRequestHandler? GetResourceRequestHandler(IBrowser browser, IFrame frame, IRequest request, bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
            => null;
    }

    internal void DisposeProfile()
    {
        profile?.Dispose();
        profile = null;
    }

    private static string Embedded(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"NoireLib.BrowserHost.{name}");
        if (stream == null)
            return string.Empty;

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
