using System.Net;
using Lattice.Client;
using Lattice.Server;

namespace Lattice;

public readonly struct PacketContext
{
    public NetBase Net { get; }

    public NetServer? Server { get; }

    public NetClient? Client { get; }

    public NetConnection? Sender { get; }

    public IPEndPoint EndPoint { get; }

    public ushort TypeId { get; }

    internal PacketContext(NetBase net, NetServer? server, NetClient? client, NetConnection? sender,
        IPEndPoint endPoint, ushort typeId)
    {
        Net      = net;
        Server   = server;
        Client   = client;
        Sender   = sender;
        EndPoint = endPoint;
        TypeId   = typeId;
    }
}