namespace Lattice.Transport.Security;

internal sealed class ReplayWindow
{
    private const int Blocks = 128;
    private const int BlockBits = 64;

    private const long Width = (Blocks - 1) * BlockBits;

    private readonly object gate = new();
    private readonly ulong[] ring = new ulong[Blocks];

    private long highest;

    internal bool Accept(long counter)
    {
        if (counter <= 0) return false;

        lock (gate)
        {
            var block = counter / BlockBits;

            if (counter > highest)
            {
                var current = highest / BlockBits;
                var advance = Math.Min(block - current, Blocks);

                for (var i = 1; i <= advance; i++)
                    ring[(current + i) % Blocks] = 0;

                highest = counter;
            }
            else if (highest - counter >= Width)
                return false;

            var index = (int)(block % Blocks);
            var bit   = 1UL << (int)(counter % BlockBits);

            if ((ring[index] & bit) != 0) return false;

            ring[index] |= bit;

            return true;
        }
    }
}