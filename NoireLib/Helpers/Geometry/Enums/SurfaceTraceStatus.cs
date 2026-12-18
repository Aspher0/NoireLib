namespace NoireLib.Helpers;

/// <summary>Indicates whether the supplied geometric search completed.</summary>
public enum SurfaceTraceStatus
{
    /// <summary>Invalid input or an unrepresentable result; no partial hits are returned.</summary>
    InvalidInput,

    /// <summary>All eligible triangles were considered.</summary>
    Complete,

    /// <summary>A traversal budget was exceeded; no partial hits are returned.</summary>
    BudgetExceeded
}
