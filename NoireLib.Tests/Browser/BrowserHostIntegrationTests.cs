using FluentAssertions;
using NoireLib.Browser.Shared;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using Xunit;

namespace NoireLib.Tests;

/// <summary>
/// Drives the real hosts over their pipe, as the plugin does: NoireLib's one-page host, and the demo's browser app built
/// on it. Needs the hosts built next to the repository; each test is skipped without its host.
/// </summary>
public class BrowserHostIntegrationTests
{
    private static string? Built(string relative)
    {
        var dir = AppContext.BaseDirectory;
        for (var i = 0; i < 8 && dir != null; i++)
        {
            var candidate = Path.Combine(dir, relative);
            if (File.Exists(candidate))
                return candidate;
            dir = Path.GetDirectoryName(dir);
        }

        return null;
    }

    private sealed class Client : IDisposable
    {
        private readonly NamedPipeClientStream pipe;
        private readonly List<byte[]> events = new();
        private readonly object sync = new();
        private readonly Thread reader;

        public Client(string name)
        {
            pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            pipe.Connect(30000);
            reader = new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        var payload = BrowserWire.ReadFrame(pipe);
                        if (payload == null)
                            return;
                        lock (sync)
                            events.Add(payload);
                    }
                }
                catch (Exception)
                {
                }
            })
            { IsBackground = true };
            reader.Start();
        }

        public void Send(Action<BinaryWriter> write)
        {
            var frame = BrowserWire.Frame(write);
            pipe.Write(frame, 0, frame.Length);
            pipe.Flush();
        }

        // Waits for an event of the type whose payload the predicate accepts.
        public T Wait<T>(BrowserEvent type, Func<BinaryReader, T?> read, TimeSpan timeout) where T : struct
        {
            var deadline = DateTime.UtcNow + timeout;
            var seen = 0;
            while (DateTime.UtcNow < deadline)
            {
                byte[][] snapshot;
                lock (sync)
                    snapshot = events.ToArray();

                for (; seen < snapshot.Length; seen++)
                {
                    var payload = snapshot[seen];
                    if ((BrowserEvent)payload[0] != type)
                        continue;

                    using var r = new BinaryReader(new MemoryStream(payload, 1, payload.Length - 1), Encoding.UTF8);
                    if (read(r) is { } value)
                        return value;
                }

                Thread.Sleep(50);
            }

            throw new TimeoutException($"no {type} event within {timeout.TotalSeconds:0} s ({events.Count} events seen)");
        }

        public void Dispose() => pipe.Dispose();
    }

    // Starts a host, says hello, runs the body, shuts the host down. The data directory stays: its host.log is the
    // trace of a failed run.
    private static void Drive(string host, Action<Client> body, string? data = null)
    {
        data ??= Path.Combine(Path.GetTempPath(), "NoireBrowserTest", Guid.NewGuid().ToString("N"));
        using var process = Launch(host, data, out var client);
        try
        {
            body(client);

            client.Send(w => w.Write((byte)BrowserCommand.Shutdown));
            process.WaitForExit(20000).Should().BeTrue("the host exits on Shutdown");
        }
        finally
        {
            client.Dispose();
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    // A host connected and ready, as the plugin starts one.
    private static Process Launch(string host, string data, out Client client)
    {
        var pipeName = $"NoireBrowserTest.{Environment.ProcessId}.{Guid.NewGuid():N}";
        var token = Guid.NewGuid().ToString("N");
        var info = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var arg in new[] { "--pipe", pipeName, "--token", token, "--parent", Environment.ProcessId.ToString(), "--data", data })
            info.ArgumentList.Add(arg);

        var process = Process.Start(info)!;
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        client = new Client(pipeName);
        client.Send(w => new HelloCommand(token, BrowserWire.ProtocolVersion).Write(w));
        var ready = client.Wait(BrowserEvent.Ready, r => (ReadyEvent?)ReadyEvent.Read(r), TimeSpan.FromSeconds(60));
        ready.ProtocolVersion.Should().Be(BrowserWire.ProtocolVersion);
        ready.CefVersion.Should().NotBeEmpty();
        return process;
    }

    // A host left behind on the profile (a plugin reload that could not end it) must not keep the next one from
    // starting, nor have Chromium open the next one's arguments as pages: the newest takes over.
    [Fact]
    public void ASecondHost_OnTheSameData_EndsTheFirst_AndStarts()
    {
        var host = Built(Path.Combine("NoireLib.BrowserHost", "bin", "Debug", "NoireLib.BrowserHost.exe"));
        if (host == null)
            return;

        var data = Path.Combine(Path.GetTempPath(), "NoireBrowserTest", Guid.NewGuid().ToString("N"));
        using var first = Launch(host, data, out var firstClient);
        try
        {
            firstClient.Send(w => new CreateCommand(1, 320, 180, "https://example.com", true, 1f, false).Write(w));
            firstClient.Wait(BrowserEvent.Texture, r => { var e = TextureEvent.Read(r); return e.Id == 1 ? e : (TextureEvent?)null; }, TimeSpan.FromSeconds(60));

            Drive(host, client =>
            {
                first.WaitForExit(10000).Should().BeTrue("the newer host ends the one holding the profile");
                client.Send(w => new CreateCommand(1, 320, 180, "https://example.com", true, 1f, false).Write(w));
                client.Wait(BrowserEvent.Title, r => { var e = TextEvent.Read(BrowserEvent.Title, r); return e.Id == 1 && e.Text.Contains("Example") ? e : (TextEvent?)null; }, TimeSpan.FromSeconds(60));
            }, data);
        }
        finally
        {
            firstClient.Dispose();
            if (!first.HasExited)
                first.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void TheHost_ServesAPage_AndItsEvents_OverThePipe()
    {
        var host = Built(Path.Combine("NoireLib.BrowserHost", "bin", "Debug", "NoireLib.BrowserHost.exe"));
        if (host == null)
            return; // the host is a separate build; without it there is nothing to drive

        Drive(host, client =>
        {
            client.Send(w => new CreateCommand(1, 640, 360, "https://example.com", true, 1f, true).Write(w));
            var texture = client.Wait(BrowserEvent.Texture, r => { var e = TextureEvent.Read(r); return e.Id == 1 ? e : (TextureEvent?)null; }, TimeSpan.FromSeconds(60));
            texture.Handle.Should().NotBe(0, "the page has a shared texture the game device can open");
            texture.Width.Should().Be(640);
            texture.Height.Should().Be(360);

            client.Wait(BrowserEvent.Loading, r => { var e = LoadingEvent.Read(r); return e.Id == 1 && !e.IsLoading ? e : (LoadingEvent?)null; }, TimeSpan.FromSeconds(60));
            var title = client.Wait(BrowserEvent.Title, r => { var e = TextEvent.Read(BrowserEvent.Title, r); return e.Id == 1 && e.Text.Contains("Example") ? e : (TextEvent?)null; }, TimeSpan.FromSeconds(30));
            title.Text.Should().Contain("Example Domain");

            // Input must not fault the host.
            client.Send(w => new MouseMoveCommand(1, 320, 180, BrowserModifiers.None).Write(w));
            client.Send(w => new MouseButtonCommand(1, 320, 180, BrowserMouseButton.Left, true, 1, BrowserModifiers.None).Write(w));
            client.Send(w => new MouseButtonCommand(1, 320, 180, BrowserMouseButton.Left, false, 1, BrowserModifiers.None).Write(w));
            client.Send(w => new WheelCommand(1, 320, 180, 0, -120, BrowserModifiers.None).Write(w));
            client.Send(w => new KeyCommand(1, 0x41, 0, true, false, BrowserModifiers.None).Write(w));
            client.Send(w => new CharCommand(1, 'a', BrowserModifiers.None).Write(w));
            client.Send(w => new KeyCommand(1, 0x41, 0, false, false, BrowserModifiers.None).Write(w));
            client.Send(w => new IdCommand(BrowserCommand.MouseLeave, 1).Write(w));

            // Sync: the page reports where it went and what happens on it; another screen replays it.
            var nav = client.Wait(BrowserEvent.Sync, r => { var e = TextEvent.Read(BrowserEvent.Sync, r); return e.Id == 1 && e.Text.Contains("\"nav\"") && e.Text.Contains("example.com") ? e : (TextEvent?)null; }, TimeSpan.FromSeconds(30));
            client.Send(w => new CreateCommand(2, 320, 180, "about:blank", true, 1f, true).Write(w));
            client.Wait(BrowserEvent.Texture, r => { var e = TextureEvent.Read(r); return e.Id == 2 ? e : (TextureEvent?)null; }, TimeSpan.FromSeconds(60));
            client.Send(w => new TextCommand(BrowserCommand.ApplySync, 2, nav.Text).Write(w));
            client.Wait(BrowserEvent.Title, r => { var e = TextEvent.Read(BrowserEvent.Title, r); return e.Id == 2 && e.Text.Contains("Example") ? e : (TextEvent?)null; }, TimeSpan.FromSeconds(60));
            client.Wait(BrowserEvent.Loading, r => { var e = LoadingEvent.Read(r); return e.Id == 2 && !e.IsLoading ? e : (LoadingEvent?)null; }, TimeSpan.FromSeconds(60));

            client.Send(w => new TextCommand(BrowserCommand.Script, 1, "location.hash = '#linked'").Write(w));
            var hash = client.Wait(BrowserEvent.Sync, r => { var e = TextEvent.Read(BrowserEvent.Sync, r); return e.Id == 1 && e.Text.Contains("\"hash\"") ? e : (TextEvent?)null; }, TimeSpan.FromSeconds(30));
            hash.Text.Should().Contain("#linked");
            client.Send(w => new TextCommand(BrowserCommand.ApplySync, 2, hash.Text).Write(w));
            client.Wait(BrowserEvent.Url, r => { var e = TextEvent.Read(BrowserEvent.Url, r); return e.Id == 2 && e.Text.EndsWith("#linked") ? e : (TextEvent?)null; }, TimeSpan.FromSeconds(30));
            client.Send(w => new IdCommand(BrowserCommand.Close, 2).Write(w));

            client.Send(w => new ResizeCommand(1, 320, 240).Write(w));
            var resized = client.Wait(BrowserEvent.Texture, r => { var e = TextureEvent.Read(r); return e.Id == 1 && e.Width == 320 ? e : (TextureEvent?)null; }, TimeSpan.FromSeconds(30));
            resized.Handle.Should().NotBe(0);
            resized.Handle.Should().NotBe(texture.Handle, "a resize makes a new texture");

            client.Send(w => new IdCommand(BrowserCommand.Close, 1).Write(w));
            client.Wait(BrowserEvent.Closed, r => (IdEvent?)IdEvent.Read(BrowserEvent.Closed, r), TimeSpan.FromSeconds(30));
        });
    }

    // A host that wrote no pid file (an older build) still holds the profile: the next host cannot start, and Chromium
    // relays its command line to the first one. That relay must open nothing.
    [Fact]
    public void ARelaunch_OnAHeldProfile_OpensNoWindow()
    {
        var host = Built(Path.Combine("NoireLib.BrowserHost", "bin", "Debug", "NoireLib.BrowserHost.exe"));
        if (host == null)
            return;

        var data = Path.Combine(Path.GetTempPath(), "NoireBrowserTest", Guid.NewGuid().ToString("N"));
        using var first = Launch(host, data, out var firstClient);
        try
        {
            File.Delete(Path.Combine(data, "host.pid"));

            var pipeName = $"NoireBrowserTest.{Environment.ProcessId}.{Guid.NewGuid():N}";
            var token = Guid.NewGuid().ToString("N");
            var info = new ProcessStartInfo(host) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var arg in new[] { "--pipe", pipeName, "--token", token, "--parent", Environment.ProcessId.ToString(), "--data", data })
                info.ArgumentList.Add(arg);

            using var second = Process.Start(info)!;
            second.BeginErrorReadLine();
            second.BeginOutputReadLine();
            using (var client = new Client(pipeName))
            {
                client.Send(w => new HelloCommand(token, BrowserWire.ProtocolVersion).Write(w));
                client.Wait(BrowserEvent.Error, r => (TextEvent?)TextEvent.Read(BrowserEvent.Error, r), TimeSpan.FromSeconds(60));
            }

            second.WaitForExit(20000).Should().BeTrue("a host whose Chromium cannot start exits");
            Thread.Sleep(2000);
            first.Refresh();
            first.HasExited.Should().BeFalse("the first host keeps running");
            first.MainWindowHandle.Should().Be(IntPtr.Zero, "the relaunch opens no window");
            using var log = new StreamReader(new FileStream(Path.Combine(data, "host.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            log.ReadToEnd().Should().Contain("a second process started on this profile; ignored");
        }
        finally
        {
            firstClient.Dispose();
            if (!first.HasExited)
                first.Kill(entireProcessTree: true);
        }
    }

    // A Chrome Web Store extension, fetched by id: the host installs it, asks to be restarted and exits; started again,
    // it loads it. Needs the network, like the other tests here.
    [Fact]
    public void TheBrowserApp_InstallsAStoreExtension_AndLoadsItWhenStartedAgain()
    {
        var host = Built(Path.Combine("NoireDraw3DDemoPlugin", "Browser", "Host", "bin", "Debug", "NoireBrowser.exe"));
        if (host == null)
            return;

        const string darkReader = "eimadpbcbfnmbkopoojfekhnkhdbieeh";
        var data = Path.Combine(Path.GetTempPath(), "NoireBrowserTest", Guid.NewGuid().ToString("N"));
        using (var first = Launch(host, data, out var client))
        {
            try
            {
                client.Send(w => new CreateCommand(1, 960, 540, "noire://extensions", true, 1f, false).Write(w));
                // A fresh profile builds its shields first; on a loaded machine the page took 55 s to be created.
                client.Wait(BrowserEvent.Title, r => { var e = TextEvent.Read(BrowserEvent.Title, r); return e.Id == 1 && e.Text == "Extensions" ? e : (TextEvent?)null; }, TimeSpan.FromSeconds(120));
                client.Send(w => new TextCommand(BrowserCommand.Script, 1, $"fetch('noire://api/chrome-extension-install?id={darkReader}')").Write(w));
                var restart = client.Wait(BrowserEvent.Restart, r => (TextEvent?)TextEvent.Read(BrowserEvent.Restart, r), TimeSpan.FromSeconds(90));
                restart.Text.Should().Be("Loading Dark Reader…", "the screens show it until the host is back");
                first.WaitForExit(30000).Should().BeTrue("a host that asked to be restarted exits by itself");
            }
            finally
            {
                client.Dispose();
                if (!first.HasExited)
                    first.Kill(entireProcessTree: true);
            }
        }

        File.ReadAllText(Path.Combine(data, "extensions", "extensions.json")).Should().Contain(darkReader);
        File.ReadAllText(Path.Combine(data, "extensions", darkReader, "manifest.json")).Should().Contain("\"key\"", "the store's key keeps the store's id");

        Drive(host, client =>
        {
            client.Send(w => new CreateCommand(1, 640, 360, "https://example.com", true, 1f, false).Write(w));
            client.Wait(BrowserEvent.Title, r => { var e = TextEvent.Read(BrowserEvent.Title, r); return e.Id == 1 && e.Text.Contains("Example") ? e : (TextEvent?)null; }, TimeSpan.FromSeconds(60));
        }, data);

        using var log = new StreamReader(new FileStream(Path.Combine(data, "host.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
        log.ReadToEnd().Should().Contain("loading 1 extension(s)");
    }

    // The demo's browser, in the persistent profile the game uses: its own pages load there, and it answers app messages.
    [Fact]
    public void TheBrowserApp_ServesItsPages_InTheProfile_AndAnswersAppMessages()
    {
        var host = Built(Path.Combine("NoireDraw3DDemoPlugin", "Browser", "Host", "bin", "Debug", "NoireBrowser.exe"));
        if (host == null)
            return;

        Drive(host, client =>
        {
            client.Send(w => new CreateCommand(1, 960, 540, "noire://history", true, 1f, false).Write(w));
            client.Wait(BrowserEvent.Texture, r => { var e = TextureEvent.Read(r); return e.Id == 1 ? e : (TextureEvent?)null; }, TimeSpan.FromSeconds(60));
            client.Wait(BrowserEvent.Title, r => { var e = TextEvent.Read(BrowserEvent.Title, r); return e.Id == 1 && e.Text == "History" ? e : (TextEvent?)null; }, TimeSpan.FromSeconds(60));

            client.Send(w => new AppMessageCommand(1, "newtab", "noire://bookmarks").Write(w));
            var stats = client.Wait(BrowserEvent.AppMessage, r => { var e = AppMessageEvent.Read(r); return e.Id == 1 && e.Name == "stats" && e.Payload.Contains("\"tabs\":2") ? e : (AppMessageEvent?)null; }, TimeSpan.FromSeconds(30));
            stats.Payload.Should().Contain("\"active\":1", "a new tab is shown");
            client.Wait(BrowserEvent.Title, r => { var e = TextEvent.Read(BrowserEvent.Title, r); return e.Id == 1 && e.Text == "Bookmarks" ? e : (TextEvent?)null; }, TimeSpan.FromSeconds(30));

            client.Send(w => new IdCommand(BrowserCommand.Close, 1).Write(w));
            client.Wait(BrowserEvent.Closed, r => (IdEvent?)IdEvent.Read(BrowserEvent.Closed, r), TimeSpan.FromSeconds(30));
        });
    }
}
