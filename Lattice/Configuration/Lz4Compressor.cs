using System.Buffers;
using System.Buffers.Binary;

namespace Lattice.Configuration;

public sealed class Lz4Compressor : IPacketCompressor
{
    private const int MinMatch     = 4;
    private const int LastLiterals = 5;
    private const int MatchLimit   = 12;
    private const int MaxDistance  = 65535;
    private const int TokenFull    = 15;

    private const int HashLog  = 12;
    private const int HashSize = 1 << HashLog;

    public bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, out int written)
    {
        written = 0;

        if (source.Length == 0) return false;

        var op = 0;

        if (source.Length < MatchLimit)
        {
            if (!WriteLiterals(source, destination, ref op)) return false;

            written = op;

            return true;
        }

        var table = ArrayPool<int>.Shared.Rent(HashSize);

        try
        {
            var anchor = 0;
            var ip     = 0;
            var limit  = source.Length - MatchLimit;
            var end    = source.Length - LastLiterals;

            while (ip < limit)
            {
                var hash      = Hash(BinaryPrimitives.ReadUInt32LittleEndian(source[ip..]));
                var candidate = table[hash] - 1;

                table[hash] = ip + 1;

                if (candidate < 0 || candidate >= ip || ip - candidate > MaxDistance
                    || BinaryPrimitives.ReadUInt32LittleEndian(source[candidate..])
                    != BinaryPrimitives.ReadUInt32LittleEndian(source[ip..]))
                {
                    ip++;
                    continue;
                }

                var match = MinMatch;

                while (ip + match < end && source[candidate + match] == source[ip + match])
                    match++;

                if (!WriteMatch(source.Slice(anchor, ip - anchor), ip - candidate, match, destination, ref op))
                    return false;

                ip    += match;
                anchor = ip;
            }

            if (!WriteLiterals(source[anchor..], destination, ref op)) return false;

            written = op;

            return true;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(table);
        }
    }

    public bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        var ip = 0;
        var op = 0;

        while (ip < source.Length)
        {
            var token         = source[ip++];
            var literalLength = token >> 4;

            if (literalLength == TokenFull && !ReadExtra(source, ref ip, ref literalLength)) return false;

            if (ip + literalLength > source.Length || op + literalLength > destination.Length) return false;

            source.Slice(ip, literalLength).CopyTo(destination.Slice(op, literalLength));

            ip += literalLength;
            op += literalLength;

            if (ip == source.Length) break;

            if (ip + 2 > source.Length) return false;

            var distance = BinaryPrimitives.ReadUInt16LittleEndian(source[ip..]);

            ip += 2;

            if (distance == 0 || distance > op) return false;

            var matchLength = token & TokenFull;

            if (matchLength == TokenFull && !ReadExtra(source, ref ip, ref matchLength)) return false;

            matchLength += MinMatch;

            if (op + matchLength > destination.Length) return false;

            var match = op - distance;

            if (distance >= matchLength)
            {
                destination.Slice(match, matchLength).CopyTo(destination[op..]);
            }
            else
            {
                for (var i = 0; i < matchLength; i++)
                    destination[op + i] = destination[match + i];
            }

            op += matchLength;
        }

        return op == destination.Length;
    }

    private static int Hash(uint value) => (int)(value * 2654435761u >> (32 - HashLog));

    private static bool WriteMatch(ReadOnlySpan<byte> literals, int distance, int match,
        Span<byte> destination, ref int op)
    {
        var matchLength = match - MinMatch;

        if (op >= destination.Length) return false;

        destination[op++] = (byte)((Math.Min(literals.Length, TokenFull) << 4) | Math.Min(matchLength, TokenFull));

        if (literals.Length >= TokenFull && !WriteExtra(literals.Length - TokenFull, destination, ref op)) return false;

        if (!WriteBytes(literals, destination, ref op)) return false;

        if (op + 2 > destination.Length) return false;

        BinaryPrimitives.WriteUInt16LittleEndian(destination[op..], (ushort)distance);

        op += 2;

        return matchLength < TokenFull || WriteExtra(matchLength - TokenFull, destination, ref op);
    }

    private static bool WriteLiterals(ReadOnlySpan<byte> literals, Span<byte> destination, ref int op)
    {
        if (op >= destination.Length) return false;

        destination[op++] = (byte)(Math.Min(literals.Length, TokenFull) << 4);

        if (literals.Length >= TokenFull && !WriteExtra(literals.Length - TokenFull, destination, ref op)) return false;

        return WriteBytes(literals, destination, ref op);
    }

    private static bool WriteExtra(int remaining, Span<byte> destination, ref int op)
    {
        while (remaining >= 255)
        {
            if (op >= destination.Length) return false;

            destination[op++] = 255;
            remaining        -= 255;
        }

        if (op >= destination.Length) return false;

        destination[op++] = (byte)remaining;

        return true;
    }

    private static bool WriteBytes(ReadOnlySpan<byte> source, Span<byte> destination, ref int op)
    {
        if (op + source.Length > destination.Length) return false;

        source.CopyTo(destination[op..]);

        op += source.Length;

        return true;
    }

    private static bool ReadExtra(ReadOnlySpan<byte> source, ref int ip, ref int length)
    {
        byte value;

        do
        {
            if (ip >= source.Length) return false;

            value   = source[ip++];
            length += value;

            if (length < 0) return false;
        }
        while (value == 255);

        return true;
    }
}