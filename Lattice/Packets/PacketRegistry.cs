using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Lattice.Logging;

namespace Lattice.Packets;

public static class PacketRegistry
{
    private readonly struct Entry
    {
        public readonly PacketReliability Reliability;
        public readonly NetworkChannel Channel;
        public readonly Type? Definition;

        public Entry(PacketReliability reliability, NetworkChannel channel, Type? definition)
        {
            Reliability = reliability;
            Channel     = channel;
            Definition  = definition;
        }
    }

    private static readonly ConcurrentDictionary<ushort, Entry> Entries = new();

    public static bool Register(ushort typeId, PacketReliability reliability, NetworkChannel channel, Type? definition = null)
    {
        if (typeId > PacketFormat.MaxTypeId)
        {
            Log.Error($"Packet type {typeId} does not fit in a {PacketFormat.Width} type id.");
            return false;
        }

        var entry = new Entry(reliability, channel, definition);

        if (Entries.TryAdd(typeId, entry)) return true;

        var existing = Entries[typeId];

        if (existing.Definition == definition) return true;

        Log.Warn($"Packet type {typeId} is claimed by both {existing.Definition?.Name ?? "a manual registration"} " +
                 $"and {definition?.Name ?? "a manual registration"}; the first one keeps it.");

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Knows(ushort typeId) => Entries.ContainsKey(typeId);

    public static bool TryGet(ushort typeId, out PacketReliability reliability, out NetworkChannel channel)
    {
        if (Entries.TryGetValue(typeId, out var entry))
        {
            reliability = entry.Reliability;
            channel     = entry.Channel;

            return true;
        }

        reliability = PacketReliability.Unreliable;
        channel     = NetworkChannel.Default;

        return false;
    }
}