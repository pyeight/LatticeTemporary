using System.Collections.Concurrent;
using System.Text;

namespace Lattice.Utils;

public static class NetworkStringPool
{
    private static readonly ConcurrentDictionary<uint, string> Pool = new();

    public static string GetOrAdd(ReadOnlySpan<byte> utf8Bytes)
    {
        if (utf8Bytes.IsEmpty) return string.Empty;

        var hash = HashCalculator.ComputeHashOfBytes(utf8Bytes);

        if (Pool.TryGetValue(hash, out var cachedString) && Matches(cachedString, utf8Bytes)) return cachedString;

        var newString = Encoding.UTF8.GetString(utf8Bytes);
        Pool[hash] = newString;
        return newString;
    }

    private static bool Matches(string cached, ReadOnlySpan<byte> utf8Bytes)
    {
        if (Encoding.UTF8.GetByteCount(cached) != utf8Bytes.Length) return false;

        Span<byte> bytes = utf8Bytes.Length <= 256 ? stackalloc byte[utf8Bytes.Length] : new byte[utf8Bytes.Length];

        Encoding.UTF8.GetBytes(cached.AsSpan(), bytes);

        return bytes.SequenceEqual(utf8Bytes);
    }

    internal static void Clear() => Pool.Clear();
}