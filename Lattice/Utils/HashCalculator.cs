namespace Lattice.Utils;

internal static class HashCalculator
{
    private const uint Offset = 2166136261u;
    private const uint Prime = 16777619u;

    public static uint ComputeHashOfBytes(ReadOnlySpan<byte> bytes)
    {
        unchecked
        {
            var hash = Offset;

            foreach (var b in bytes)
            {
                hash ^= b;
                hash *= Prime;
            }

            return hash;
        }
    }
}