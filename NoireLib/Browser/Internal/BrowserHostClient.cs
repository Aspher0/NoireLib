using Dalamud.Plugin.Services;
using NoireLib.Browser.Shared;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using static TerraFX.Interop.Windows.Windows;

namespace NoireLib.Browser.Internal;

// The host process and its pipe. Events arrive on the reader thread and are handed out on the framework tick.
internal sealed unsafe class BrowserHostClient : IDisposable
{
    private const int MaxRestarts = 5;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(30);

    // The host opens its pipe before Chromium starts; Ready follows Chromium. The first start after an update can
    // take most of this while Windows scans the new binaries.
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(120);

    // How long a launch waits for the game's device, whose adapter the host must share, before taking the default one.
    private static readonly TimeSpan AdapterWait = TimeSpan.FromSeconds(10);

    private readonly string executable;
    private readonly string dataDirectory;
    private readonly ConcurrentQueue<Action> pending = new();
    private readonly object writeSync = new();
    private readonly Func<IReadOnlyList<BrowserSurface>> surfaces;
    private readonly Func<bool> needed;
    private Process? process;
    private NamedPipeClientStream? pipe;
    private Thread? reader;
    private int restarts;
    private DateTime lastStart;
    private volatile bool disposed;
    private volatile bool ready;

    // Bumped by every launch and stop. An exit or a closed pipe from an earlier launch says nothing about this one.
    private int generation;

    private bool launchPending;
    private DateTime launchRequested;

    // The host announced it exits to be started again: its exit is a relaunch, not a crash.
    private bool restartAnnounced;

    public BrowserHostClient(string executable, string dataDirectory, Func<IReadOnlyList<BrowserSurface>> surfaces, Func<bool> needed)
    {
        this.executable = executable;
        this.dataDirectory = dataDirectory;
        this.surfaces = surfaces;
        this.needed = needed;
    }

    public BrowserHostState State { get; private set; } = BrowserHostState.Stopped;

    public string ChromiumVersion { get; private set; } = string.Empty;

    public event Action<BrowserHostState>? StateChanged;

    public bool IsReady => ready;

    // Framework thread.
    public void Start()
    {
        if (disposed || State is BrowserHostState.Starting or BrowserHostState.Running)
            return;

        if (!File.Exists(executable))
        {
            SetState(BrowserHostState.Missing);
            return;
        }

        restarts = 0;
        RequestLaunch();
    }

    private void RequestLaunch()
    {
        launchPending = true;
        launchRequested = DateTime.UtcNow;
        SetState(BrowserHostState.Starting);
        TryLaunch();
    }

    // Framework thread. Launches once the game's device is known, or after waiting for it long enough.
    private void TryLaunch()
    {
        if (!launchPending || disposed)
            return;

        var adapter = AdapterLuid();
        if (adapter == 0 && DateTime.UtcNow - launchRequested < AdapterWait)
            return;

        launchPending = false;
        Launch(adapter);
    }

    private void Launch(long adapter)
    {
        // One host per data directory: a second one would find the profile taken and fail.
        KillProcess();
        var launch = ++generation;
        lastStart = DateTime.UtcNow;
        var pipeName = $"NoireBrowser.{Environment.ProcessId}.{Guid.NewGuid():N}";
        var token = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(dataDirectory);

        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            WorkingDirectory = Path.GetDirectoryName(executable) ?? string.Empty,
        };
        info.ArgumentList.Add("--pipe");
        info.ArgumentList.Add(pipeName);
        info.ArgumentList.Add("--token");
        info.ArgumentList.Add(token);
        info.ArgumentList.Add("--parent");
        info.ArgumentList.Add(Environment.ProcessId.ToString());
        info.ArgumentList.Add("--data");
        info.ArgumentList.Add(dataDirectory);
        info.ArgumentList.Add("--adapter");
        info.ArgumentList.Add(adapter.ToString());
        info.ArgumentList.Add("--lang");
        info.ArgumentList.Add(UiLanguage());

        try
        {
            process = Process.Start(info);
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, "The browser host could not start.", "[Browser] ");
            SetState(BrowserHostState.Crashed);
            return;
        }

        if (process == null)
        {
            SetState(BrowserHostState.Crashed);
            return;
        }

        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => pending.Enqueue(() => OnProcessExited(launch));
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
                NoireLogger.LogDebug(e.Data, "[BrowserHost] ");
        };
        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
                NoireLogger.LogDebug(e.Data, "[BrowserHost] ");
        };
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        SetState(BrowserHostState.Starting);

        var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe = stream;
        reader = new Thread(() => ReadLoop(stream, token, launch)) { IsBackground = true, Name = "NoireBrowserClient" };
        reader.Start();
    }

    private void ReadLoop(NamedPipeClientStream stream, string token, int launch)
    {
        try
        {
            stream.Connect((int)ConnectTimeout.TotalMilliseconds);
            Write(stream, BrowserWire.Frame(w => new HelloCommand(token, BrowserWire.ProtocolVersion).Write(w)));

            while (!disposed)
            {
                var payload = BrowserWire.ReadFrame(stream);
                if (payload == null)
                    break;

                pending.Enqueue(() => Handle(payload));
            }
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException or InvalidDataException or InvalidOperationException)
        {
            NoireLogger.LogWarning($"Browser host pipe closed: {ex.Message}", "[Browser] ");
        }

        pending.Enqueue(() => OnProcessExited(launch));
    }

    // Framework thread.
    private void Handle(byte[] payload)
    {
        using var stream = new MemoryStream(payload, writable: false);
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        var type = (BrowserEvent)r.ReadByte();
        switch (type)
        {
            case BrowserEvent.Ready:
            {
                var e = ReadyEvent.Read(r);
                ChromiumVersion = e.CefVersion;
                ready = true;
                restarts = 0;
                SetState(BrowserHostState.Running);
                foreach (var surface in surfaces())
                {
                    Send(w => surface.CreateCommand().Write(w));
                    surface.SendSettings();
                }

                NoireLogger.LogInfo($"Browser host ready, Chromium {e.CefVersion}.", "[Browser] ");
                break;
            }

            case BrowserEvent.Texture:
            {
                var e = TextureEvent.Read(r);
                Find(e.Id)?.OnTexture(e.Handle, e.Width, e.Height);
                break;
            }

            case BrowserEvent.Title:
            {
                var e = TextEvent.Read(type, r);
                Find(e.Id)?.OnTitle(e.Text);
                break;
            }

            case BrowserEvent.Url:
            {
                var e = TextEvent.Read(type, r);
                Find(e.Id)?.OnUrl(e.Text);
                break;
            }

            case BrowserEvent.Console:
            {
                var e = TextEvent.Read(type, r);
                Find(e.Id)?.OnConsole(e.Text);
                break;
            }

            case BrowserEvent.Error:
            {
                var e = TextEvent.Read(type, r);
                NoireLogger.LogWarning($"Browser surface {e.Id}: {e.Text}", "[Browser] ");
                break;
            }

            case BrowserEvent.Loading:
            {
                var e = LoadingEvent.Read(r);
                Find(e.Id)?.OnLoading(e.IsLoading, e.CanGoBack, e.CanGoForward);
                break;
            }

            case BrowserEvent.Cursor:
            {
                var e = CursorEvent.Read(r);
                Find(e.Id)?.OnCursor(e.Cursor);
                break;
            }

            case BrowserEvent.Crashed:
                Find(IdEvent.Read(type, r).Id)?.OnCrashed();
                break;

            case BrowserEvent.Closed:
                break;

            case BrowserEvent.Restart:
            {
                var e = TextEvent.Read(type, r);
                restartAnnounced = true;
                NoireLogger.LogInfo($"Browser host restarts: {e.Text}", "[Browser] ");
                foreach (var surface in surfaces())
                    surface.OnHostRestarting(e.Text);
                break;
            }

            case BrowserEvent.AppMessage:
            {
                var e = AppMessageEvent.Read(r);
                Find(e.Id)?.OnAppMessage(e.Name, e.Payload);
                break;
            }

            case BrowserEvent.Sync:
            {
                var e = TextEvent.Read(type, r);
                Find(e.Id)?.OnSync(e.Text);
                break;
            }
        }
    }

    private BrowserSurface? Find(int id)
    {
        foreach (var surface in surfaces())
        {
            if (surface.Id == id)
                return surface;
        }

        return null;
    }

    // Any thread. Dropped while the host is not connected; the create command is replayed when it is.
    public void Send(Action<BinaryWriter> write)
    {
        var stream = pipe;
        if (disposed || stream == null || !stream.IsConnected)
            return;

        try
        {
            Write(stream, BrowserWire.Frame(write));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            NoireLogger.LogWarning($"Browser host write failed: {ex.Message}", "[Browser] ");
        }
    }

    private void Write(Stream stream, byte[] frame)
    {
        lock (writeSync)
        {
            stream.Write(frame, 0, frame.Length);
            stream.Flush();
        }
    }

    // Framework thread. Runs the queued events and restarts a host that died or never got ready.
    public void Tick()
    {
        TryLaunch();
        if (State == BrowserHostState.Starting && !launchPending && !ready && DateTime.UtcNow - lastStart > ReadyTimeout)
        {
            NoireLogger.LogWarning($"Browser host not ready after {ReadyTimeout.TotalSeconds:0} s.", "[Browser] ");
            OnProcessExited(generation);
        }

        while (pending.TryDequeue(out var action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                NoireLogger.LogError(ex, "A browser host event failed.", "[Browser] ");
            }
        }
    }

    private void OnProcessExited(int launch)
    {
        if (disposed || launch != generation || State == BrowserHostState.Stopped)
            return;

        ready = false;
        CloseStreams();
        KillProcess();
        foreach (var surface in surfaces())
            surface.OnHostLost();

        if (restartAnnounced)
        {
            restartAnnounced = false;
            RequestLaunch();
            return;
        }

        var uptime = DateTime.UtcNow - lastStart;
        if (needed() && restarts < MaxRestarts)
        {
            restarts++;
            NoireLogger.LogWarning($"Browser host exited after {uptime.TotalSeconds:0} s, restart {restarts}/{MaxRestarts}.", "[Browser] ");
            SetState(BrowserHostState.Crashed);
            RequestLaunch();
            return;
        }

        SetState(needed() ? BrowserHostState.Crashed : BrowserHostState.Stopped);
    }

    // Framework thread. Ends the host once no surface needs it.
    public void Stop()
    {
        if (State == BrowserHostState.Stopped)
            return;

        Send(w => w.Write((byte)BrowserCommand.Shutdown));
        var running = process;
        launchPending = false;
        restartAnnounced = false;
        generation++;
        ready = false;
        CloseStreams();
        SetState(BrowserHostState.Stopped);
        if (running == null)
            return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (!running.WaitForExit(3000))
                    running.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
            }
            finally
            {
                running.Dispose();
            }
        });
        process = null;
    }

    // The current host and its Chromium children, at once.
    private void KillProcess()
    {
        var running = process;
        process = null;
        if (running == null)
            return;

        try
        {
            if (!running.HasExited)
                running.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
        finally
        {
            running.Dispose();
        }
    }

    private void CloseStreams()
    {
        var stream = pipe;
        pipe = null;
        try
        {
            stream?.Dispose();
        }
        catch (Exception)
        {
        }
    }

    private void SetState(BrowserHostState state)
    {
        if (State == state)
            return;

        State = state;
        StateChanged?.Invoke(state);
    }

    // Dalamud's interface language, for Chromium's locale and Accept-Language.
    private static string UiLanguage()
    {
        try
        {
            var lang = NoireService.PluginInterface.UiLanguage;
            return lang switch
            {
                "fr" => "fr-FR",
                "de" => "de-DE",
                "ja" => "ja-JP",
                "zh" => "zh-CN",
                "ko" => "ko-KR",
                _ => "en-US",
            };
        }
        catch (Exception)
        {
            return "en-US";
        }
    }

    // The game's adapter, so the host's textures open on the game's device.
    private static long AdapterLuid()
    {
        try
        {
            var device = Draw3D.NoireDraw3D.RequireDevice().Device;
            IDXGIDevice* dxgi = null;
            if (device->QueryInterface(__uuidof<IDXGIDevice>(), (void**)&dxgi) < 0 || dxgi == null)
                return 0;

            try
            {
                IDXGIAdapter* adapter = null;
                if (dxgi->GetAdapter(&adapter) < 0 || adapter == null)
                    return 0;

                try
                {
                    DXGI_ADAPTER_DESC desc;
                    adapter->GetDesc(&desc);
                    return ((long)desc.AdapterLuid.HighPart << 32) | (uint)desc.AdapterLuid.LowPart;
                }
                finally
                {
                    adapter->Release();
                }
            }
            finally
            {
                dxgi->Release();
            }
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public void Dispose()
    {
        if (disposed)
            return;

        disposed = true;
        Stop();
    }
}
