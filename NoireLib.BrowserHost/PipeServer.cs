using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;

namespace NoireLib.BrowserHost;

// One client, the plugin. Frames in are handed to the dispatcher on the reader thread; frames out are serialized.
internal sealed class PipeServer : IDisposable
{
    private readonly NamedPipeServerStream pipe;
    private readonly object writeSync = new();
    private readonly Action<BinaryReader> dispatch;
    private Thread? reader;
    private volatile bool closed;

    public PipeServer(string name, Action<BinaryReader> dispatch)
    {
        this.dispatch = dispatch;
        pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 1 << 16, 1 << 16);
    }

    public event Action? Disconnected;

    public bool IsConnected => pipe.IsConnected && !closed;

    public void WaitForClient(TimeSpan timeout)
    {
        var task = pipe.WaitForConnectionAsync();
        if (!task.Wait(timeout))
            throw new TimeoutException("no client connected to the pipe");

        reader = new Thread(ReadLoop) { IsBackground = true, Name = "NoireBrowserPipe" };
        reader.Start();
    }

    public void Send(byte[] frame)
    {
        if (closed || !pipe.IsConnected)
            return;

        try
        {
            lock (writeSync)
            {
                pipe.Write(frame, 0, frame.Length);
                pipe.Flush();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Close();
        }
    }

    private void ReadLoop()
    {
        try
        {
            while (!closed)
            {
                var payload = Browser.Shared.BrowserWire.ReadFrame(pipe);
                if (payload == null)
                    break;

                using var stream = new MemoryStream(payload, writable: false);
                using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
                try
                {
                    dispatch(r);
                }
                catch (Exception ex)
                {
                    HostLog.Error("command failed", ex);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException)
        {
            HostLog.Warn($"pipe closed: {ex.Message}");
        }
        finally
        {
            Close();
        }
    }

    private void Close()
    {
        if (closed)
            return;

        closed = true;
        Disconnected?.Invoke();
    }

    public void Dispose()
    {
        closed = true;
        try
        {
            pipe.Dispose();
        }
        catch (Exception)
        {
        }
    }
}
