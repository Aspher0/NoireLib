using System.Collections.Generic;
using CefSharp;

namespace NoireLib.BrowserHost;

// Chromium's answer to a second process on the same profile is to open that process's arguments as pages in a window
// of its own. A host has no window: the relaunch is answered as handled and nothing opens.
internal sealed class RelaunchGuard : IBrowserProcessHandler
{
    public void OnContextInitialized()
    {
    }

    public void OnScheduleMessagePumpWork(long delay)
    {
    }

    public bool OnAlreadyRunningAppRelaunch(IReadOnlyDictionary<string, string> commandLine, string currentDirectory)
    {
        HostLog.Warn("a second process started on this profile; ignored");
        return true;
    }

    public void Dispose()
    {
    }
}
