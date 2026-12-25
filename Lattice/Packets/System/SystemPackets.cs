namespace Lattice.Packets.System;

internal static class SystemPackets
{
    private const int Slots = 256;

    private static readonly PacketReliability[] Reliabilities = new PacketReliability[Slots];
    private static readonly NetworkChannel[] Channels = new NetworkChannel[Slots];
    private static readonly bool[] Known = new bool[Slots];

    static SystemPackets()
    {
        Add(SystemPacketType.Connect,           PacketReliability.Reliable,         SystemChannel.Session);
        Add(SystemPacketType.ConnectApprove,    PacketReliability.Reliable,         SystemChannel.Session);
        Add(SystemPacketType.ConnectDeny,       PacketReliability.Reliable,         SystemChannel.Session);
        Add(SystemPacketType.ConnectChallenge,  PacketReliability.Unreliable,       SystemChannel.Session);
        Add(SystemPacketType.KeyExchange,       PacketReliability.Reliable,         SystemChannel.Session);
        Add(SystemPacketType.KeyExchangeAck,    PacketReliability.Reliable,         SystemChannel.Session);
        Add(SystemPacketType.Disconnect,        PacketReliability.Reliable,         SystemChannel.Session);
        Add(SystemPacketType.Kick,              PacketReliability.Reliable,         SystemChannel.Session);
        Add(SystemPacketType.ServerClose,       PacketReliability.Reliable,         SystemChannel.Session);
        Add(SystemPacketType.ClientJoined,      PacketReliability.ReliableOrdered,  SystemChannel.Session);
        Add(SystemPacketType.ClientLeft,        PacketReliability.ReliableOrdered,  SystemChannel.Session);
        Add(SystemPacketType.Heartbeat,         PacketReliability.Unreliable,       SystemChannel.Heartbeat);
        Add(SystemPacketType.HeartbeatAck,      PacketReliability.Unreliable,       SystemChannel.Heartbeat);
        Add(SystemPacketType.Probe,             PacketReliability.Unreliable,       SystemChannel.Session);
        Add(SystemPacketType.ProbeReply,        PacketReliability.Unreliable,       SystemChannel.Session);
        Add(SystemPacketType.Acknowledge,       PacketReliability.Unreliable,       SystemChannel.Acknowledge);
        Add(SystemPacketType.ChunkAcknowledge,  PacketReliability.Unreliable,       SystemChannel.Acknowledge);
        Add(SystemPacketType.ChunkTest,          PacketReliability.Unreliable,       SystemChannel.ChunkSize);
        Add(SystemPacketType.ChunkTestAck,       PacketReliability.Unreliable,       SystemChannel.ChunkSize);
    }

    internal static bool IsAlwaysPlaintext(ushort typeId) => typeId
        is (ushort)SystemPacketType.Connect
        or (ushort)SystemPacketType.KeyExchange
        or (ushort)SystemPacketType.ConnectDeny
        or (ushort)SystemPacketType.ConnectChallenge
        or (ushort)SystemPacketType.Probe
        or (ushort)SystemPacketType.ProbeReply;

    internal static bool Knows(ushort typeId) => typeId < Slots && Known[typeId];

    internal static PacketReliability ReliabilityOf(ushort typeId) => Reliabilities[typeId];

    internal static NetworkChannel ChannelOf(ushort typeId) => Channels[typeId];

    private static void Add(SystemPacketType type, PacketReliability reliability, SystemChannel channel)
    {
        Reliabilities[(byte)type] = reliability;
        Channels[(byte)type]      = new NetworkChannel((byte)channel);
        Known[(byte)type]         = true;
    }
}