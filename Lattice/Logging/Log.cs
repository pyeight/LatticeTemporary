namespace Lattice.Logging;

internal static class Log
{
    private static ILatticeLogger logger = NullLogger.Instance;

    internal static void Use(ILatticeLogger? sink) => logger = sink ?? NullLogger.Instance;

    internal static void Trace(string message)
    {
        if (logger.IsEnabled(LogLevel.Trace))
            logger.Log(LogLevel.Trace, message);
    }

    internal static void Debug(string message)
    {
        if (logger.IsEnabled(LogLevel.Debug))
            logger.Log(LogLevel.Debug, message);
    }

    internal static void Info(string message)
    {
        if (logger.IsEnabled(LogLevel.Info))
            logger.Log(LogLevel.Info, message);
    }

    internal static void Warn(string message)
    {
        if (logger.IsEnabled(LogLevel.Warning))
            logger.Log(LogLevel.Warning, message);
    }

    internal static void Error(string message)
    {
        if (logger.IsEnabled(LogLevel.Error))
            logger.Log(LogLevel.Error, message);
    }
}