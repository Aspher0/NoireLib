using NoireLib.Helpers;
using System;
using System.IO;
using System.Reflection;

namespace NoireLib.Database;

internal static class NoireDatabasePluginHost
{
    private const string DisposeKey = "NoireLib.Database";

    public static void Install(Assembly pluginAssembly)
    {
        var configDirectory = FileHelper.GetPluginConfigDirectory();

        NoireDatabase.DatabaseDirectory = configDirectory == null ? null : Path.Combine(configDirectory, "Databases");
        NoireDatabase.LogSink = Log;

        if (!NoireLibMain.IsRegisteredOnDispose(DisposeKey))
            NoireLibMain.RegisterOnDispose(DisposeKey, Uninstall);

        NoireDatabase.Initialize(pluginAssembly);
    }

    private static void Uninstall()
    {
        NoireDatabase.DisposeAll();

        // A write after teardown would otherwise open a database again behind the unloading plugin.
        NoireDatabase.DatabaseDirectory = null;
    }

    private static void Log(DatabaseLogLevel level, string message, Exception? exception)
    {
        switch (level)
        {
            case DatabaseLogLevel.Error when exception != null:
                NoireLogger.LogError(exception, message);
                break;

            case DatabaseLogLevel.Error:
                NoireLogger.LogError(message);
                break;

            case DatabaseLogLevel.Warning:
                NoireLogger.LogWarning(message);
                break;

            case DatabaseLogLevel.Info:
                NoireLogger.LogInfo(message);
                break;

            default:
                NoireLogger.LogDebug(message);
                break;
        }
    }
}
