namespace NoireLib.Helpers;

/// <summary>Describes the outcome of a one-shot scene depth read.</summary>
public enum SceneDepthReadStatus
{
    /// <summary>The game or the required framework context is unavailable.</summary>
    Unavailable,
    /// <summary>The named depth target supplied a stored D24 value.</summary>
    Observed,
    /// <summary>Another request owns the readback slot.</summary>
    Busy,
    /// <summary>The request was cancelled or the library shut down.</summary>
    Cancelled,
    /// <summary>The deadline or the nonblocking poll limit was reached.</summary>
    TimedOut,
    /// <summary>The requested native texel is outside the active extent.</summary>
    InvalidTexel,
    /// <summary>The focused physical pointer could not be read consistently.</summary>
    PointerUnavailable,
    /// <summary>The client pixel and the native depth index cannot be matched one to one.</summary>
    MappingMismatch,
    /// <summary>The source, window or game session changed.</summary>
    SourceChanged,
    /// <summary>The target format, device, dimensions or sampling configuration is unsupported.</summary>
    Unsupported,
    /// <summary>The graphics operation failed.</summary>
    DeviceError
}
