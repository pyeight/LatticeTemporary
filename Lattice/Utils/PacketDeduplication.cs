using System.Buffers;
using System.Collections.Concurrent;
using Lattice.Logging;

namespace Lattice.Utils;

internal sealed class PacketDeduplication
{
    private static readonly TimeSpan MemoryDuration = TimeSpan.FromSeconds(30);
    private const int CleanupInterval = 100;

    private readonly ConcurrentDictionary<PacketKey, DateTime> processed = new();

    private int counter;

    internal bool IsDuplicate(PacketKey key)
    {
        if (++counter >= CleanupInterval)
        {
            counter = 0;
            Cleanup();
        }

        return !processed.TryAdd(key, DateTime.UtcNow);
    }

    internal void Clear()
    {
        processed.Clear();
        Log.Trace("Packet deduplication cache cleared.");
    }

    private void Cleanup()
    {
        var count = processed.Count;

        if (count == 0) return;

        var keysToRemove = ArrayPool<PacketKey>.Shared.Rent(count);
        var removeCount = 0;
        var now = DateTime.UtcNow;

        foreach (var pair in processed)
        {
            if (removeCount == count) break;

            if (now - pair.Value > MemoryDuration)
                keysToRemove[removeCount++] = pair.Key;
        }

        for (var i = 0; i < removeCount; i++)
            processed.TryRemove(keysToRemove[i], out _);

        if (removeCount > 0)
            Log.Trace($"Cleaned up {removeCount} old packet records.");

        ArrayPool<PacketKey>.Shared.Return(keysToRemove);
    }
}