using System.Net;
using Lattice.Packets;

namespace Lattice.Transport;

internal readonly struct PacketDelivery
{
    private readonly NetBase net;
    private readonly ChunkHeader.Fields header;
    private readonly PacketReader reader;
    private readonly IPEndPoint from;

    internal PacketDelivery(NetBase net, in ChunkHeader.Fields header, PacketReader reader, IPEndPoint from)
    {
        this.net    = net;
        this.header = header;
        this.reader = reader;
        this.from   = from;
    }

    internal void Run() => net.Deliver(header, reader, from);

    internal void Discard() => PacketReader.Return(reader);
}