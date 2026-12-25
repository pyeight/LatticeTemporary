using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using Lattice.Joining;
using Lattice.Logging;
using Lattice.Packets;

namespace Lattice.Transport;

public sealed class StreamTransport : ITransport
{
    public const byte TransportId = TransportIds.Stream;

    private const int Framing = 2;
    private const int LargestMessage = 2048;

    internal const int QueueDepth = 64;
    internal const int ReliableDepth = 512;

    private static readonly TimeSpan HelloAgain = TimeSpan.FromSeconds(15);

    private readonly BlockingCollection<byte[]> outgoing = new(new ConcurrentQueue<byte[]>());
    private readonly ConcurrentQueue<(byte[] Data, byte From)> received = new();
    private readonly RelayPlace place;
    private readonly bool useTls;

    private TcpClient? client;
    private Stream? stream;
    private Thread? reader;
    private Thread? writer;
    private DateTime lastHello;
    private volatile bool running;
    private volatile bool welcomed;

    public StreamTransport(RelayPlace place, bool useTls = false)
    {
        this.place  = place;
        this.useTls = useTls;
    }

    public byte Id => TransportId;

    public string Name => "Stream";

    public bool IsAvailable => place.StreamPort > 0 && place.Host.Length > 0;

    public bool IsReliable => true;

    public bool IsOrdered => true;

    public bool HasPathLimit => false;

    public JoinTarget? LocalTarget => running ? JoinTarget.Stream(RelayPlace.Hex(place.Session)) : null;

    public bool IsCarried => welcomed;

    public void Start()
    {
        if (running) return;

        try
        {
            client = new TcpClient { NoDelay = true };

            client.Connect(place.Host, place.StreamPort);

            stream = Wrap(client);
        }
        catch (Exception ex)
        {
            Log.Info($"Could not open a stream to {place.Host}:{place.StreamPort}: {ex.Message}");

            client?.Close();
            client = null;

            return;
        }

        running = true;

        reader = new Thread(Read) { IsBackground = true, Name = "LatticeStreamRead" };
        writer = new Thread(Write) { IsBackground = true, Name = "LatticeStreamWrite" };

        reader.Start();
        writer.Start();

        SayHello();
    }

    public void Send(ArraySegment<byte> data, IPEndPoint to, PacketReliability reliability)
    {
        if (!running) return;

        if (!SyntheticAddress.TryRead(to.Address, out var transport, out var peer) || transport != TransportId) return;

        if (peer > byte.MaxValue) return;

        var isReliable = reliability.HasFlag(PacketReliability.Reliable);
        var waiting = outgoing.Count;

        if (WouldDrop(waiting, isReliable)) return;

        if (isReliable && waiting >= ReliableDepth)
            Log.Warn($"The stream is {waiting} messages behind and this one has to arrive, so it is queued anyway.");

        var message = new byte[Framing + RelayProtocol.DataOverhead + data.Count];
        var length = RelayProtocol.DataOverhead + data.Count;

        message[0] = (byte)(length >> 8);
        message[1] = (byte)length;
        message[2] = RelayProtocol.Data;
        message[3] = (byte)peer;

        Buffer.BlockCopy(data.Array!, data.Offset, message, Framing + RelayProtocol.DataOverhead, data.Count);

        Queue(message);
    }

    public int Receive(byte[] buffer, out IPEndPoint from)
    {
        from = SyntheticAddress.For(TransportId, 0);

        if (!running)
        {
            Thread.Sleep(10);
            return 0;
        }

        Keep();

        if (!received.TryDequeue(out var message))
        {
            Thread.Sleep(1);
            return 0;
        }

        if (message.Data.Length > buffer.Length) return 0;

        message.Data.CopyTo(buffer, 0);

        from = SyntheticAddress.For(TransportId, message.From);

        return message.Data.Length;
    }

    public bool Owns(IPEndPoint endPoint)
        => SyntheticAddress.TryRead(endPoint.Address, out var transport, out _) && transport == TransportId;

    public string Describe(IPEndPoint endPoint)
        => SyntheticAddress.TryRead(endPoint.Address, out _, out var peer)
            ? $"stream peer {peer}"
            : endPoint.ToString();

    public void Dispose()
    {
        if (running)
        {
            Queue([0, 1, RelayProtocol.Bye]);

            Thread.Sleep(20);
        }

        running  = false;
        welcomed = false;

        outgoing.CompleteAdding();

        try
        {
            stream?.Dispose();
            client?.Close();
        }
        catch (Exception)
        {
        }

        stream = null;
        client = null;
    }

    internal static bool WouldDrop(int waiting, bool isReliable) => !isReliable && waiting >= QueueDepth;

    private void Queue(byte[] message)
    {
        try
        {
            outgoing.Add(message);
        }
        catch (Exception)
        {
        }
    }

    private void Keep()
    {
        if (DateTime.UtcNow - lastHello > HelloAgain)
            SayHello();
    }

    private void SayHello()
    {
        var length = RelayProtocol.HelloBytes;
        var hello = new byte[Framing + length];

        hello[0] = (byte)(length >> 8);
        hello[1] = (byte)length;
        hello[2] = RelayProtocol.Hello;

        Buffer.BlockCopy(place.Session, 0, hello, 3, RelayProtocol.SessionBytes);

        hello[3 + RelayProtocol.SessionBytes] = place.Peer;

        Buffer.BlockCopy(place.Ticket, 0, hello, 4 + RelayProtocol.SessionBytes, RelayProtocol.TicketBytes);

        lastHello = DateTime.UtcNow;

        Queue(hello);
    }

    private void Write()
    {
        try
        {
            foreach (var message in outgoing.GetConsumingEnumerable())
            {
                if (!running) break;

                stream!.Write(message, 0, message.Length);
                stream.Flush();
            }
        }
        catch (Exception ex)
        {
            if (running)
                Log.Debug($"The stream stopped taking anything: {ex.Message}");
        }
    }

    private void Read()
    {
        var header = new byte[Framing];
        var body = new byte[LargestMessage];

        try
        {
            while (running)
            {
                if (!Fill(header, Framing)) break;

                var length = (header[0] << 8) | header[1];

                if (length is <= 0 or > LargestMessage) break;

                if (!Fill(body, length)) break;

                switch (body[0])
                {
                    case RelayProtocol.Welcome when length >= 2 && body[1] == place.Peer:
                        if (!welcomed)
                            Log.Info($"The relay at {place.Host} is carrying this session over a stream, as peer {place.Peer}.");

                        welcomed = true;
                        break;

                    case RelayProtocol.Data when length > RelayProtocol.DataOverhead:
                        var payload = new byte[length - RelayProtocol.DataOverhead];

                        Buffer.BlockCopy(body, RelayProtocol.DataOverhead, payload, 0, payload.Length);

                        received.Enqueue((payload, body[1]));
                        break;

                    default:
                        break;
                }
            }
        }
        catch (Exception ex)
        {
            if (running)
                Log.Debug($"The stream stopped saying anything: {ex.Message}");
        }
    }

    private bool Fill(byte[] buffer, int count)
    {
        var read = 0;

        while (read < count)
        {
            var got = stream!.Read(buffer, read, count - read);

            if (got <= 0) return false;

            read += got;
        }

        return true;
    }

    private Stream Wrap(TcpClient connected)
    {
        if (!useTls) return connected.GetStream();

        var secure = new SslStream(connected.GetStream(), false);

        secure.AuthenticateAsClient(place.Host);

        return secure;
    }
}