namespace NoireLib.Database;

/// <summary>
/// How severe a line passed to <see cref="NoireDatabase.LogSink"/> is.
/// </summary>
public enum DatabaseLogLevel
{
    /// <summary>
    /// Detail a reader asks for.
    /// </summary>
    Debug,
    /// <summary>
    /// Something the database system did.
    /// </summary>
    Info,
    /// <summary>
    /// Something a reader has to know about.
    /// </summary>
    Warning,
    /// <summary>
    /// Something failed.
    /// </summary>
    Error
}
