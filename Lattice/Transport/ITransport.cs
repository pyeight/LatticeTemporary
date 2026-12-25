using System.Net;
using Lattice.Joining;
using Lattice.Packets;

namespace Lattice.Transport;

public interface ITransport : IDisposable
{
    byte Id { get; }

    string Name { get; }

    bool IsAvailable { get; }

    bool IsReliable { get; }

    bool IsOrdered { get; }

    bool HasPathLimit { get; }

    JoinTarget? LocalTarget { get; }

    void Start();

    void Send(ArraySegment<byte> data, IPEndPoint to, PacketReliability reliability);

    int Receive(byte[] buffer, out IPEndPoint from);

    bool Owns(IPEndPoint endPoint);

    string Describe(IPEndPoint endPoint);
}