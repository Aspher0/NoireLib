using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using CefSharp;
using CefSharp.OffScreen;
using NoireLib.Browser.Shared;

namespace NoireLib.BrowserHost;

/// <summary>
/// The host process: Chromium, the pipe to the plugin, and the surfaces it asks for. A host of its own calls
/// <see cref="Run"/> from its <c>Main</c> with its <see cref="BrowserHostApp"/>.
/// </summary>
/// <remarks>
/// <c>--pipe &lt;name&gt; --token &lt;secret&gt; --parent &lt;pid&gt; --data &lt;dir&gt; [--adapter &lt;luid&gt;] [--lang &lt;xx-XX&gt;]</c> serves the plugin;
/// <c>--selftest &lt;url&gt; &lt;out.png&gt; [width height] --data &lt;dir&gt; [--click x,y] [--settle seconds] [--wait seconds] [--profile] [--eval script]</c> renders one surface to a file and prints what the script returned.
/// </remarks>
public static class BrowserHostRuntime
{
    private static readonly Dictionary<int, HostSurface> Surfaces = new();
    private static readonly object SurfacesSync = new();
    private static readonly ManualResetEventSlim Exit = new(false);
    private static BrowserHostApp app = new();
    private static HostEnvironment? environment;
    private static readonly object ReadySync = new();
    private static readonly RelaunchGuard Relaunch = new();
    private static PipeServer? pipe;
    private static string token = string.Empty;
    private static bool helloSeen;
    private static bool initialized;
    private static bool readySent;

    /// <summary>Runs the host until the plugin disconnects or exits. Returns the process exit code.</summary>
    public static int Run(string[] args, BrowserHostApp? hostApp = null)
    {
        app = hostApp ?? new BrowserHostApp();
        var options = ParseArgs(args);
        // CEF checks that the profile sits under its root by comparing paths: separators must agree.
        var dataDirectory = Path.GetFullPath(options.GetValueOrDefault("data") ?? Path.Combine(Path.GetTempPath(), "NoireBrowser"));
        var ended = HostInstance.TakeOver(dataDirectory);
        HostLog.Open(dataDirectory);
        if (ended != 0)
            HostLog.Warn($"the previous host or its Chromium processes still held this data directory; {ended} process(es) ended");

        if (options.ContainsKey("selftest"))
            return SelfTest.Run(options, dataDirectory, app);

        if (!options.TryGetValue("pipe", out var pipeName) || pipeName == null || !options.TryGetValue("parent", out var parentText) || !int.TryParse(parentText, out var parentPid))
        {
            HostLog.Error("usage: --pipe <name> --token <secret> --parent <pid> --data <dir> [--adapter <luid>] [--lang <xx-XX>]");
            return 2;
        }

        token = options.GetValueOrDefault("token") ?? string.Empty;
        long.TryParse(options.GetValueOrDefault("adapter"), out var adapterLuid);

        try
        {
            StartWatchdog(parentPid);

            // The pipe first: the plugin connects at once and waits for Ready while Chromium starts, however long the
            // first start after an update takes.
            var clock = Stopwatch.StartNew();
            pipe = new PipeServer(pipeName, Dispatch);
            pipe.Disconnected += () => Exit.Set();
            pipe.WaitForClient(TimeSpan.FromSeconds(30));
            var connected = clock.ElapsedMilliseconds;

            var device = SharedDevice.Create(adapterLuid);
            if (device == null)
            {
                Fail("no D3D11 device; surfaces cannot be shared");
                return 3;
            }

            environment = new HostEnvironment(dataDirectory, options.GetValueOrDefault("lang") ?? "en-US", device);
            if (!Initialize(environment, app))
            {
                Fail("Chromium did not start; see host.log and cef.log in the data directory");
                return 4;
            }

            MarkInitialized();
            HostLog.Info($"ready in {clock.ElapsedMilliseconds} ms (pipe {connected} ms), pid {Environment.ProcessId}, parent {parentPid}, Chromium {Cef.ChromiumVersion}");

            Exit.Wait();
            HostLog.Info("shutting down");
            return 0;
        }
        catch (Exception ex)
        {
            HostLog.Error("fatal", ex);
            return 1;
        }
        finally
        {
            Shutdown();
        }
    }

    private static Dictionary<string, string?> ParseArgs(string[] args)
    {
        var options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var positional = 0;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--", StringComparison.Ordinal))
            {
                var name = args[i][2..];
                var value = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : null;
                options[name] = value;
            }
            else
            {
                options[$"arg{positional++}"] = args[i];
            }
        }

        return options;
    }

    // Exits with the parent, whatever happened to the pipe.
    private static void StartWatchdog(int parentPid)
    {
        var thread = new Thread(() =>
        {
            try
            {
                using var parent = Process.GetProcessById(parentPid);
                parent.WaitForExit();
            }
            catch (Exception)
            {
            }

            HostLog.Info("parent gone");
            Exit.Set();
            Thread.Sleep(3000);
            System.Environment.Exit(0);
        })
        { IsBackground = true, Name = "NoireBrowserWatchdog" };
        thread.Start();
    }

    // CEF names its locale packs by language, with a region only where it ships several.
    private static string LocalePak(string language)
    {
        var lang = language.Length >= 2 ? language[..2].ToLowerInvariant() : "en";
        return lang switch
        {
            "en" => "en-US",
            "zh" => language.Contains("TW", StringComparison.OrdinalIgnoreCase) ? "zh-TW" : "zh-CN",
            "pt" => language.Contains("BR", StringComparison.OrdinalIgnoreCase) ? "pt-BR" : "pt-PT",
            _ => lang,
        };
    }

    // Chromium, the profile, then the app's services.
    internal static bool Initialize(HostEnvironment env, BrowserHostApp hostApp)
    {
        var language = env.Language;
        var settings = new CefSettings
        {
            Locale = LocalePak(language),
            AcceptLanguageList = language.Length >= 2 ? language + "," + language[..2] + ",en" : "en-US,en",
            RootCachePath = Path.Combine(env.DataDirectory, "cef"),
            LogFile = Path.Combine(env.DataDirectory, "cef.log"),
            LogSeverity = LogSeverity.Warning,
            WindowlessRenderingEnabled = true,
            BrowserSubprocessPath = Path.Combine(AppContext.BaseDirectory, "CefSharp.BrowserSubprocess.exe"),
            UserAgentProduct = $"Chrome/{Cef.ChromiumVersion}",
        };
        settings.CefCommandLineArgs["autoplay-policy"] = "no-user-gesture-required";
        settings.CefCommandLineArgs["disable-features"] = "TranslateUI,Translate,MediaRouter,OptimizationHints";
        // Chrome's extensions need Chrome-style windows, which offscreen pages are not: the system only imported the
        // extensions other software registered for Chrome, and an install from the Web Store took the host down.
        settings.CefCommandLineArgs["disable-extensions"] = "1";
        // Chrome's own downloads and first-run work, none of which a page on a screen uses, kept off the start.
        settings.CefCommandLineArgs["disable-component-update"] = "1";
        settings.CefCommandLineArgs["disable-background-networking"] = "1";
        settings.CefCommandLineArgs["disable-default-apps"] = "1";
        settings.CefCommandLineArgs["no-first-run"] = "1";
        settings.EnableAudio();
        hostApp.ConfigureCef(settings, env);

        // A failed Initialize disposes the settings: what the error names is read before.
        var root = settings.RootCachePath;
        var clock = Stopwatch.StartNew();
        if (!Cef.Initialize(settings, performDependencyCheck: true, browserProcessHandler: Relaunch))
        {
            HostLog.Error($"Cef.Initialize failed; another process may hold {root}");
            return false;
        }

        var chromium = clock.ElapsedMilliseconds;
        if (!env.CreateProfile(TimeSpan.FromSeconds(60)))
            HostLog.Warn("the profile is still opening after 60 s; pages in it may wait");
        var profile = clock.ElapsedMilliseconds;
        hostApp.Start(env);
        HostLog.Info($"Chromium up in {chromium} ms, profile in {profile - chromium} ms, app started in {clock.ElapsedMilliseconds - profile} ms");
        return true;
    }

    private static void Dispatch(BinaryReader r)
    {
        var type = (BrowserCommand)r.ReadByte();
        if (!helloSeen)
        {
            if (type != BrowserCommand.Hello)
                throw new InvalidDataException("first frame is not Hello");

            var hello = HelloCommand.Read(r);
            if (!string.Equals(hello.Token, token, StringComparison.Ordinal))
            {
                HostLog.Error("bad token");
                Exit.Set();
                return;
            }

            lock (ReadySync)
            {
                helloSeen = true;
                SendReadyOnce();
            }

            return;
        }

        switch (type)
        {
            case BrowserCommand.Create:
            {
                var c = CreateCommand.Read(r);
                var setup = new SurfaceSetup(c.Id, c.Width, c.Height, c.Url, c.Muted, c.Zoom, c.Incognito, environment!, frame => pipe!.Send(frame));
                var surface = app.CreateSurface(setup);
                HostLog.Info($"surface {c.Id}: {c.Width}x{c.Height}, {(c.Incognito ? "incognito" : "profile")}, {c.Url}");
                lock (SurfacesSync)
                {
                    if (Surfaces.Remove(c.Id, out var old))
                        old.Dispose();
                    Surfaces[c.Id] = surface;
                }

                surface.Announce();
                break;
            }

            case BrowserCommand.Close:
            {
                var id = IdCommand.Read(type, r).Id;
                HostSurface? surface;
                lock (SurfacesSync)
                    Surfaces.Remove(id, out surface);
                surface?.Dispose();
                pipe!.Send(BrowserWire.Frame(w => new IdEvent(BrowserEvent.Closed, id).Write(w)));
                break;
            }

            case BrowserCommand.Navigate:
            {
                var c = TextCommand.Read(type, r);
                Find(c.Id)?.Navigate(c.Text);
                break;
            }

            case BrowserCommand.Script:
            {
                var c = TextCommand.Read(type, r);
                Find(c.Id)?.RunScript(c.Text);
                break;
            }

            case BrowserCommand.ApplySync:
            {
                var c = TextCommand.Read(type, r);
                Find(c.Id)?.ApplySync(c.Text);
                break;
            }

            case BrowserCommand.SyncEnabled:
            {
                var c = FlagCommand.Read(type, r);
                Find(c.Id)?.SetSyncEnabled(c.Value);
                break;
            }

            case BrowserCommand.AppMessage:
            {
                var c = AppMessageCommand.Read(r);
                Find(c.Id)?.OnAppMessage(c.Name, c.Payload);
                break;
            }

            case BrowserCommand.Back:
                Find(IdCommand.Read(type, r).Id)?.Back();
                break;
            case BrowserCommand.Forward:
                Find(IdCommand.Read(type, r).Id)?.Forward();
                break;
            case BrowserCommand.Stop:
                Find(IdCommand.Read(type, r).Id)?.Stop();
                break;
            case BrowserCommand.MouseLeave:
                Find(IdCommand.Read(type, r).Id)?.MouseLeave();
                break;
            case BrowserCommand.Reload:
            {
                var c = FlagCommand.Read(type, r);
                Find(c.Id)?.Reload(c.Value);
                break;
            }

            case BrowserCommand.Focus:
            {
                var c = FlagCommand.Read(type, r);
                Find(c.Id)?.SetFocus(c.Value);
                break;
            }

            case BrowserCommand.Mute:
            {
                var c = FlagCommand.Read(type, r);
                Find(c.Id)?.SetMuted(c.Value);
                break;
            }

            case BrowserCommand.Resize:
            {
                var c = ResizeCommand.Read(r);
                Find(c.Id)?.Resize(c.Width, c.Height);
                break;
            }

            case BrowserCommand.Zoom:
            {
                var c = ZoomCommand.Read(r);
                Find(c.Id)?.SetZoom(c.Zoom);
                break;
            }

            case BrowserCommand.MouseMove:
            {
                var c = MouseMoveCommand.Read(r);
                Find(c.Id)?.MouseMove(c.X, c.Y, CefInput.Flags(c.Modifiers));
                break;
            }

            case BrowserCommand.MouseButton:
            {
                var c = MouseButtonCommand.Read(r);
                Find(c.Id)?.MouseButton(c.X, c.Y, CefInput.Button(c.Button), c.Down, c.ClickCount, CefInput.Flags(c.Modifiers));
                break;
            }

            case BrowserCommand.Wheel:
            {
                var c = WheelCommand.Read(r);
                Find(c.Id)?.Wheel(c.X, c.Y, c.DeltaX, c.DeltaY, CefInput.Flags(c.Modifiers));
                break;
            }

            case BrowserCommand.Key:
            {
                var c = KeyCommand.Read(r);
                Find(c.Id)?.Key(c.VirtualKey, c.ScanCode, c.Down, c.System, CefInput.Flags(c.Modifiers));
                break;
            }

            case BrowserCommand.Char:
            {
                var c = CharCommand.Read(r);
                Find(c.Id)?.Char(c.CodePoint, CefInput.Flags(c.Modifiers));
                break;
            }

            case BrowserCommand.Shutdown:
                Exit.Set();
                break;

            default:
                HostLog.Warn($"unknown command {type}");
                break;
        }
    }

    /// <summary>Ends the host so the plugin starts it again at once, every surface replayed: for what Chromium reads only at start, such as extensions to load. Not a crash to the plugin.</summary>
    /// <param name="message">What every screen shows until the host is back, such as "Loading Dark Reader…"; also logged.</param>
    public static void RequestRestart(string message)
    {
        HostLog.Info($"restart requested: {message}");
        try
        {
            pipe?.Send(BrowserWire.Frame(w => new TextEvent(BrowserEvent.Restart, 0, message).Write(w)));
        }
        catch (Exception ex)
        {
            HostLog.Warn($"restart not announced: {ex.Message}");
        }

        Exit.Set();
    }

    // Ready goes out once both the plugin said hello and Chromium runs, whichever came last.
    private static void MarkInitialized()
    {
        lock (ReadySync)
        {
            initialized = true;
            SendReadyOnce();
        }
    }

    // Under ReadySync.
    private static void SendReadyOnce()
    {
        if (readySent || !helloSeen || !initialized)
            return;

        readySent = true;
        pipe!.Send(BrowserWire.Frame(w => new ReadyEvent(BrowserWire.ProtocolVersion, Cef.ChromiumVersion).Write(w)));
    }

    // The plugin hears why the host is about to exit.
    private static void Fail(string message)
    {
        HostLog.Error(message);
        try
        {
            pipe?.Send(BrowserWire.Frame(w => new TextEvent(BrowserEvent.Error, 0, message).Write(w)));
        }
        catch (Exception)
        {
        }
    }

    private static HostSurface? Find(int id)
    {
        lock (SurfacesSync)
            return Surfaces.GetValueOrDefault(id);
    }

    // A loaded machine can keep Chromium closing for long; the host still ends, for whoever waits on it.
    private static readonly TimeSpan ShutdownDeadline = TimeSpan.FromSeconds(15);
    private static string shutdownStep = "pages";

    private static void StartShutdownDeadline()
    {
        var thread = new Thread(() =>
        {
            Thread.Sleep(ShutdownDeadline);
            HostLog.Warn($"shutdown still in {shutdownStep} after {ShutdownDeadline.TotalSeconds:0} s; exiting");
            System.Environment.Exit(0);
        })
        { IsBackground = true, Name = "NoireBrowserShutdown" };
        thread.Start();
    }

    private static void Shutdown()
    {
        var clock = Stopwatch.StartNew();
        StartShutdownDeadline();
        List<HostSurface> surfaces;
        lock (SurfacesSync)
        {
            surfaces = new List<HostSurface>(Surfaces.Values);
            Surfaces.Clear();
        }

        foreach (var surface in surfaces)
        {
            try
            {
                surface.Dispose();
            }
            catch (Exception ex)
            {
                HostLog.Error("surface dispose", ex);
            }
        }

        pipe?.Dispose();
        var pages = clock.ElapsedMilliseconds;
        shutdownStep = "Chromium";
        try
        {
            environment?.DisposeProfile();
            if (Cef.IsInitialized == true)
                Cef.Shutdown();
        }
        catch (Exception ex)
        {
            HostLog.Error("Cef.Shutdown", ex);
        }

        var chromium = clock.ElapsedMilliseconds - pages;
        shutdownStep = "the app";
        try
        {
            app.Dispose();
        }
        catch (Exception ex)
        {
            HostLog.Error("app dispose", ex);
        }

        environment?.Device.Dispose();
        HostLog.Info($"shut down in {clock.ElapsedMilliseconds} ms (pages {pages} ms, Chromium {chromium} ms)");
    }
}
