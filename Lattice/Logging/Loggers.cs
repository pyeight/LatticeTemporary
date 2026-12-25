namespace Lattice.Logging;

public sealed class NullLogger : ILatticeLogger
{
    public static readonly NullLogger Instance = new();

    private NullLogger() { }

    public void Log(LogLevel level, string message) { }

    public bool IsEnabled(LogLevel level) => false;
}