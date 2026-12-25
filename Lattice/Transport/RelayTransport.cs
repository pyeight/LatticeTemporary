using System.Net;
using System.Net.Sockets;
using Lattice.Joining;
using Lattice.Logging;
using Lattice.Packets;

namespace Lattice.Transport;

public sealed class RelayTransport : ITransport
{
    public const byte TransportId = TransportIds.Relay;

    private static readonly TimeSpan HelloAgain = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan HelloUntilWelcomed = TimeSpan.FromSeconds(1);

    private readonly object gate = new();

    private UdpClient? socket;
    private IPEndPoint? relay;
    private RelayPlace place;
    private DateTime lastHello;
    private bool welcomed;
    private bool started;

    public RelayTransport(RelayPlace place) => this.place = place;

    public byte Id => TransportId;

    public string Name => "Relay";

    public bool IsAvailable => place.Session.Length == RelayProtocol.SessionBytes && place.Host.Length > 0;

    public bool IsReliable => false;

    public bool IsOrdered => false;

    public bool HasPathLimit => false;

    public JoinTarget? LocalTarget => started ? place.Target : null;

    public bool IsCarried => welcomed;

    public long SessionBytesPerSecond { get; private set; }

    public void Start()
    {
        if (started) return;

        relay = Resolve(place.Host, place.Port);

        if (relay == null) return;

        socket = new UdpClient(relay.AddressFamily);
        socket.Client.ReceiveTimeout = 250;

        started = true;

        SayHello();
    }

    public void Renew(RelayPlace renewed)
    {
        if (renewed.Peer != place.Peer || RelayPlace.Hex(renewed.Session) != RelayPlace.Hex(place.Session))
        {
            Log.Warn("A relay handed back a place in a different session, so it was ignored.");
            return;
        }

        place = renewed;

        SayHello();
    }

    public void Rebind(RelayPlace moved)
    {
        if (moved.Peer != place.Peer)
        {
            Log.Warn("A relay handed back a different peer number for the host, so the new place was ignored.");
            return;
        }

        place = moved;

        SayHello();
    }

    public void Send(ArraySegment<byte> data, IPEndPoint to, PacketReliability reliability)
    {
        if (!started || socket == null || relay == null) return;

        if (!SyntheticAddress.TryRead(to.Address, out var transport, out var peer) || transport != TransportId) return;

        if (peer > byte.MaxValue) return;

        if (!welcomed) SayHello();

        var message = new byte[RelayProtocol.DataOverhead + data.Count];

        message[0] = RelayProtocol.Data;
        message[1] = (byte)peer;

        Buffer.BlockCopy(data.Array!, data.Offset, message, RelayProtocol.DataOverhead, data.Count);

        try
        {
            socket.Send(message, message.Length, relay);
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not send to the relay: {ex.Message}");
        }
    }

    public int Receive(byte[] buffer, out IPEndPoint from)
    {
        from = SyntheticAddress.For(TransportId, 0);

        if (!started || socket == null || relay == null)
        {
            Thread.Sleep(10);
            return 0;
        }

        Keep();

        var sender = new IPEndPoint(relay.Address, 0);
        byte[] message;

        try
        {
            message = socket.Receive(ref sender);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.WouldBlock)
        {
            return 0;
        }
        catch (Exception)
        {
            if (started) Thread.Sleep(10);

            return 0;
        }

        if (!sender.Address.Equals(relay.Address) || sender.Port != relay.Port) return 0;

        if (message.Length == 0) return 0;

        switch (message[0])
        {
            case RelayProtocol.Welcome when message.Length >= 2 && message[1] == place.Peer:
                if (!welcomed)
                    Log.Info($"The relay at {place.Host} is carrying for this session, as peer {place.Peer}.");

                welcomed = true;

                if (message.Length >= RelayProtocol.WelcomeWithBudgetBytes)
                    SessionBytesPerSecond = RelayProtocol.ReadBudget(message);

                return 0;

            case RelayProtocol.Data when message.Length > RelayProtocol.DataOverhead:
                var payload = message.Length - RelayProtocol.DataOverhead;

                if (payload > buffer.Length) return 0;

                Buffer.BlockCopy(message, RelayProtocol.DataOverhead, buffer, 0, payload);

                from = SyntheticAddress.For(TransportId, message[1]);

                return payload;

            default: return 0;
        }
    }

    public bool Owns(IPEndPoint endPoint)
        => SyntheticAddress.TryRead(endPoint.Address, out var transport, out _) && transport == TransportId;

    public string Describe(IPEndPoint endPoint)
        => SyntheticAddress.TryRead(endPoint.Address, out _, out var peer)
            ? $"relay peer {peer}"
            : endPoint.ToString();

    public void Dispose()
    {
        if (started && socket != null && relay != null)
        {
            try
            {
                socket.Send([RelayProtocol.Bye], 1, relay);
            }
            catch (Exception ex)
            {
                Log.Debug($"Could not tell the relay this peer is leaving: {ex.Message}");
            }
        }

        started  = false;
        welcomed = false;

        socket?.Close();
        socket = null;
    }

    private void Keep()
    {
        var since = DateTime.UtcNow - lastHello;

        if (since > (welcomed ? HelloAgain : HelloUntilWelcomed))
            SayHello();
    }

    private void SayHello()
    {
        if (!started || socket == null || relay == null) return;

        lock (gate)
        {
            var hello = new byte[RelayProtocol.HelloBytes];

            hello[0] = RelayProtocol.Hello;

            Buffer.BlockCopy(place.Session, 0, hello, 1, RelayProtocol.SessionBytes);

            hello[1 + RelayProtocol.SessionBytes] = place.Peer;

            Buffer.BlockCopy(place.Ticket, 0, hello, 2 + RelayProtocol.SessionBytes, RelayProtocol.TicketBytes);

            lastHello = DateTime.UtcNow;

            try
            {
                socket.Send(hello, hello.Length, relay);
            }
            catch (Exception ex)
            {
                Log.Debug($"Could not say hello to the relay: {ex.Message}");
            }
        }
    }

    private static IPEndPoint? Resolve(string host, int port)
    {
        try
        {
            if (IPAddress.TryParse(host, out var parsed)) return new IPEndPoint(parsed, port);

            var addresses = Dns.GetHostAddresses(host);

            foreach (var address in addresses)
            {
                if (address.AddressFamily == AddressFamily.InterNetwork) return new IPEndPoint(address, port);
            }

            return addresses.Length > 0 ? new IPEndPoint(addresses[0], port) : null;
        }
        catch (Exception ex)
        {
            Log.Info($"Could not work out where the relay at {host} is: {ex.Message}");
            return null;
        }
    }
}