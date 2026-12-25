namespace Lattice.Logging;

public interface ILatticeLogger
{
    void Log(LogLevel level, string message);

    bool IsEnabled(LogLevel level);
}

public enum LogLevel : byte
{
    Trace = 0,

    Debug = 1,

    Info = 2,

    Warning = 3,

    Error = 4,

    None = 5
}