namespace Lattice.Joining;

public static class RelayProtocol
{
    public const byte Hello = 1;

    public const byte Welcome = 2;

    public const byte Data = 3;

    public const byte Bye = 4;

    public const int SessionBytes = 16;

    public const int TicketBytes = 20;

    public const int HelloBytes = 1 + SessionBytes + 1 + TicketBytes;

    public const int DataOverhead = 2;

    public const int WelcomeWithBudgetBytes = 6;

    public static long ReadBudget(ReadOnlySpan<byte> message)
        => message.Length < WelcomeWithBudgetBytes
            ? 0
            : ((long)message[2] << 24) | ((long)message[3] << 16) | ((long)message[4] << 8) | message[5];
}