using NoireLib.Database;
using System.Runtime.CompilerServices;

namespace NoireLib.Tests;

internal static class DatabaseTestDefaults
{
    // The test exe has an entry assembly: the default directory is a real folder in local application data, where a
    // teardown disposing a database its test never opened would create a file. Every test names its own directory.
    [ModuleInitializer]
    internal static void ClearDatabaseDirectory() => NoireDatabase.DatabaseDirectory = null;
}
