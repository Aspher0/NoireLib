using System;
using System.IO;

namespace NoireLib.BrowserHost;

/// <summary>The host's log: <c>host.log</c> in the data directory, and standard error, which reaches the plugin's log.</summary>
public static class HostLog
{
    private static readonly object Sync = new();
    private static StreamWriter? file;

    /// <summary>Starts the log file in a directory, replacing the previous one.</summary>
    public static void Open(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
            return;

        try
        {
            // Appended, so a host that failed early does not erase the trace of the one before it; restarted past 1 MB.
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "host.log");
            var info = new FileInfo(path);
            var append = info.Exists && info.Length < 1 << 20;
            var stream = new FileStream(path, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            file = new StreamWriter(stream) { AutoFlush = true };
            file.WriteLine($"---- {DateTime.Now:yyyy-MM-dd HH:mm:ss} pid {Environment.ProcessId}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"log file unavailable: {ex.Message}");
        }
    }

    /// <summary>Logs a line at information level.</summary>
    public static void Info(string message) => Write("INF", message);

    /// <summary>Logs a line at warning level.</summary>
    public static void Warn(string message) => Write("WRN", message);

    /// <summary>Logs a line at error level, with the exception when there is one.</summary>
    public static void Error(string message, Exception? ex = null) => Write("ERR", ex == null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} {level} {message}";
        lock (Sync)
        {
            Console.Error.WriteLine(line);
            if (file == null)
                return;

            // Another host may have appended since: write at the end, not where this handle last stopped.
            file.BaseStream.Seek(0, SeekOrigin.End);
            file.WriteLine(line);
        }
    }
}
