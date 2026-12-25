using Lattice.Logging;
using Lattice.Packets;

namespace Lattice.Transport;

internal sealed class PacketRouter
{
    private readonly Dictionary<ushort, IPacketHandler> handlers = new();

    internal void Register(ushort packetType, IPacketHandler handler)
    {
        if (handlers.ContainsKey(packetType))
            Log.Warn($"A second handler was registered for packet type {packetType}; the newer one replaces it.");

        handlers[packetType] = handler;
    }

    internal bool TryGet(ushort packetType, out IPacketHandler handler) => handlers.TryGetValue(packetType, out handler!);
}