using System;
using System.Threading;

namespace NoireLib.Draw3D.Core;

internal sealed record Draw3DReportRequest(Action<string?> Complete, CancellationToken Cancellation)
{
    internal void Finish(string? report)
    {
        try
        {
            Complete(Cancellation.IsCancellationRequested ? null : report);
        }
        catch (Exception ex)
        {
            NoireLogger.LogError(ex, "Draw3D: a report receiver threw.", "[Draw3D] ");
        }
    }
}
