using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace NoireLib.BrowserHost;

// One host per data directory. A host left behind by an earlier plugin instance keeps the profile, and so do the
// Chromium processes of a host that crashed: the newest host ends both before it opens the profile.
internal static class HostInstance
{
    private const string FileName = "host.pid";
    private const string SubprocessName = "CefSharp.BrowserSubprocess.exe";

    // Kills the host the pid file names, if that very process still runs, and the Chromium processes it left.
    // Returns how many processes it ended.
    public static int TakeOver(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, FileName);
        var ended = 0;
        try
        {
            Directory.CreateDirectory(dataDirectory);
            if (File.Exists(path) && Parse(File.ReadAllText(path), out var pid, out var started) && pid != Environment.ProcessId)
            {
                ended += Kill(pid, started);
                foreach (var child in Children(pid, SubprocessName))
                    ended += Kill(child, 0);
            }

            using var self = Process.GetCurrentProcess();
            File.WriteAllText(path, $"{self.Id} {self.StartTime.ToUniversalTime().Ticks}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"host.pid: {ex.Message}");
        }

        return ended;
    }

    private static bool Parse(string text, out int pid, out long started)
    {
        pid = 0;
        started = 0;
        var parts = text.Trim().Split(' ');
        return parts.Length == 2 && int.TryParse(parts[0], out pid) && long.TryParse(parts[1], out started);
    }

    // With a start time, only the process that wrote it: an unrelated process may have taken its id since.
    private static int Kill(int pid, long started)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            if (started != 0 && process.StartTime.ToUniversalTime().Ticks != started)
                return 0;

            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            return 1;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return 0;
        }
    }

    // The processes of that name whose parent was that id, alive or not: a dead parent's children keep its id.
    private static List<int> Children(int parent, string name)
    {
        var found = new List<int>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
            return found;

        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
            {
                if (entry.ParentProcessId == parent && string.Equals(entry.ExeFile, name, StringComparison.OrdinalIgnoreCase))
                    found.Add((int)entry.ProcessId);
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }

        return found;
    }

    private const uint SnapProcess = 0x2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
