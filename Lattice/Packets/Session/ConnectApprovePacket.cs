using Lattice.Packets.System;

namespace Lattice.Packets.Session;

internal sealed class ConnectApprovePacket : IPacket
{
    public uint ConnectionId;
    public byte[] Payload = [];

    public List<ClientInfo> Clients = [];

    public ushort Type => (ushort)SystemPacketType.ConnectApprove;

    public PacketReliability Reliability => PacketReliability.Reliable;

    public NetworkChannel Channel => (byte)SystemChannel.Session;

    public void Serialise(PacketWriter writer)
    {
        writer.WritePackedUInt(ConnectionId);
        writer.WriteBytes(Payload);
        writer.WriteList(Clients, (w, client) => client.Serialise(w));
    }

    public void Deserialise(PacketReader reader)
    {
        ConnectionId = reader.ReadPackedUInt();
        Payload      = reader.ReadBytes();
        Clients        = reader.ReadList(r => r.ReadNetObject<ClientInfo>()) ?? new List<ClientInfo>();
    }
}