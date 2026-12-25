using Lattice.Configuration;
using Lattice.Logging;
using Lattice.Packets.Session;
using Lattice.Packets.System;
using Lattice.Packets;
using Lattice.Transport;
using System.Buffers;
using System.Net.Sockets;
using System.Net;

namespace Lattice.Client;

public sealed class NetClient : NetBase
{
    private readonly Dictionary<uint, ClientInfo> otherClients = new();

    private byte[] joinPayload = [];
    private ConnectPacket? pendingConnection;
    private UdpClient? socket;
    private Thread? receiveThread;
    private Timer? heartbeatTimer;
    private Timer? connectionTimer;
    private IPEndPoint? server;

    private volatile bool running;
    private volatile bool connected;
    private volatile bool connecting;

    public uint Id { get; private set; }

    public string Name { get; private set; } = string.Empty;

    public bool IsConnected => connected;

    public bool IsConnecting => connecting;

    public TimeSpan Ping { get; private set; }

    public override bool IsRunning => running;

    public event Action<uint, byte[]>? OnConnect;

    public event Action<DisconnectReason, string>? OnDisconnect;

    public event Action<ClientInfo>? OnClientAdded;

    public event Action<ClientInfo, DisconnectReason>? OnClientRemoved;

    public event Action<IPEndPoint, ProbeReplyPacket>? OnProbeAnswered;

    public NetClient(NetworkConfiguration? config = null) : base(config) { }

    public void Connect(string host, int port, string name, byte[]? payload = null)
    {
        if (connected)
            throw new InvalidOperationException("This client is already connected.");

        if (connecting)
            throw new InvalidOperationException("This client is already trying to connect.");

        var address = Resolve(host);

        if (IPAddress.IsLoopback(address) && !Config.AllowLoopback)
            throw new InvalidOperationException("Connections to this machine are turned off; set AllowLoopback to allow them.");

        OpenSocket(address.AddressFamily);

        server      = new IPEndPoint(address, port);
        Name        = name;
        connecting  = true;
        joinPayload = payload ?? [];

        var connection = new ConnectPacket
        {
            Application     = Config.Identity.Application,
            Game            = Config.Identity.Game,
            GameVersion     = Config.Identity.GameVersion,
            Mod             = Config.Identity.Mod,
            ModVersion      = Config.Identity.ModVersion,
            ProtocolVersion = Config.ProtocolVersion,
            Name            = name,
            Payload         = Handshake == null ? joinPayload : [],
            PublicKey       = Handshake?.BeginClientExchange() ?? []
        };

        pendingConnection = connection;

        SendPacket(connection, server, true);

        connectionTimer = new Timer(_ => OnConnectTimeout(), null, Config.ConnectTimeout, Timeout.InfiniteTimeSpan);

        Log.Info($"Connecting to {server} as {name}...");
    }

    public void Disconnect(string message = "") => Shutdown(DisconnectReason.ClientLeft, message, true);

    public override void Dispose() => Shutdown(DisconnectReason.Shutdown, string.Empty, true);

    public void Send<T>(T packet) where T : IPacket
    {
        if (server == null || !connected)
        {
            Log.Warn("Cannot send: this client is not connected.");
            return;
        }

        SendPacket(packet, server);
    }

    private protected override void SendRaw(ArraySegment<byte> data, IPEndPoint endPoint)
    {
        if (data.Array != null)
            socket?.Client.SendTo(data.Array, data.Offset, data.Count, SocketFlags.None, endPoint);
    }

    private protected override PacketContext BuildContext(IPEndPoint from, ushort typeId)
        => new(this, null, this, null, from, typeId);

    private protected override bool Accepts(IPEndPoint from, bool isSystem)
        => server == null ? isSystem : from.Equals(server);

    private protected override void HandleSystemPacket(SystemPacketType type, PacketReader reader, IPEndPoint from)
    {
        switch (type)
        {
            case SystemPacketType.ConnectChallenge:
                Log.Info("The connection was challenged.");
                OnChallenged(reader.ReadPacket<ConnectChallengePacket>());
                break;

            case SystemPacketType.KeyExchange:
                OnKeyExchange(reader.ReadPacket<KeyExchangePacket>());
                break;

            case SystemPacketType.ConnectApprove:
                Log.Info("The connection was approved.");
                OnApproved(reader.ReadPacket<ConnectApprovePacket>());
                break;

            case SystemPacketType.ConnectDeny:
                var deny = reader.ReadPacket<ConnectDenyPacket>();
                Log.Info($"The connection was refused: {deny.Reason} ({deny.Message})");
                Shutdown(DisconnectReason.Denied, deny.Message, false);
                break;

            case SystemPacketType.Kick:
                var kick = reader.ReadPacket<KickPacket>();
                Log.Info($"You were kicked from the session: {kick.Reason}");
                Shutdown(DisconnectReason.Kicked, kick.Reason, false);
                break;

            case SystemPacketType.ServerClose:
                var close = reader.ReadPacket<ServerClosePacket>();
                Log.Info("You were kicked from the session: server closed");
                Shutdown(DisconnectReason.ServerClosed, close.Reason, false);
                break;

            case SystemPacketType.HeartbeatAck:
                var beat = reader.ReadPacket<HeartbeatAckPacket>();
                Ping = TimeSpan.FromTicks(Math.Max(0, DateTime.UtcNow.Ticks - beat.SentTicks));

                if (server != null)
                    Reliability?.SamplePing(server, Ping);

                break;

            case SystemPacketType.ClientJoined:
                var joined = reader.ReadPacket<ClientJoinedPacket>();

                lock (otherClients)
                    otherClients[joined.Client.Id] = joined.Client;

                OnClientAdded?.Invoke(joined.Client);
                break;

            case SystemPacketType.ClientLeft:
                var left = reader.ReadPacket<ClientLeftPacket>();

                ClientInfo? leaving;

                lock (otherClients)
                {
                    otherClients.TryGetValue(left.Id, out leaving);
                    otherClients.Remove(left.Id);
                }

                OnClientRemoved?.Invoke(leaving ?? new ClientInfo(left.Id, string.Empty), left.Reason);
                break;

            case SystemPacketType.ProbeReply:
                OnProbeAnswered?.Invoke(from, reader.ReadPacket<ProbeReplyPacket>());
                break;

            default:
                Log.Debug($"The client ignored a {type} packet.");
                break;
        }
    }

    private void OnChallenged(ConnectChallengePacket packet)
    {
        if (pendingConnection == null || server == null || connected)
            return;

        pendingConnection.Cookie = packet.Cookie;

        SendPacket(pendingConnection, server, true);
    }

    private void OnKeyExchange(KeyExchangePacket packet)
    {
        if (Handshake == null)
        {
            Log.Warn("A key exchange arrived but this client has encryption turned off.");
            return;
        }

        if (!Handshake.CompleteClientExchange(packet.PublicKey, packet.WrappedSession))
        {
            Shutdown(DisconnectReason.ConnectFailed, "The key exchange failed. The host may be using a different shared secret.", false);
            return;
        }

        SendPacket(new KeyExchangeAckPacket { Payload = joinPayload }, server!, true);
    }

    private void OnApproved(ConnectApprovePacket packet)
    {
        Id         = packet.ConnectionId;
        connected  = true;
        connecting = false;

        connectionTimer?.Dispose();
        connectionTimer = null;

        lock (otherClients)
            foreach (var client in packet.Clients)
                otherClients[client.Id] = client;

        heartbeatTimer = new Timer(_ => SendHeartbeat(), null, Config.HeartbeatInterval, Config.HeartbeatInterval);

        if (server != null)
            ChunkSizes.Begin(server);

        StartChunkMeasuring();
        StartBundling();
        StartPacing();

        Log.Info($"Connected as {Name} (id {Id}), {packet.Clients.Count} other client(s).");

        OnConnect?.Invoke(Id, packet.Payload);
    }

    private void SendHeartbeat()
    {
        if (!connected || server == null)
            return;

        SendPacket(new HeartbeatPacket { SentTicks = DateTime.UtcNow.Ticks }, server, true);
    }

    private void OnConnectTimeout()
    {
        if (connected || !connecting)
            return;

        Log.Warn("The server did not answer the connection attempt.");
        Shutdown(DisconnectReason.ConnectFailed,
            $"The server did not answer within {Config.ConnectTimeout.TotalSeconds:0} seconds. Check the address, the port and your firewall settings.", false);
    }

    private void Shutdown(DisconnectReason reason, string message, bool tellServer)
    {
        if (!running)
        {
            socket?.Close();
            socket = null;

            return;
        }

        if (tellServer && connected && server != null)
        {
            try
            {
                SendPacket(new DisconnectPacket(), server, true);
            }
            catch (Exception ex)
            {
                Log.Warn($"Could not send the disconnect packet to the server: {ex.Message}");
            }
        }

        running    = false;
        connected  = false;
        connecting = false;

        heartbeatTimer?.Dispose();
        heartbeatTimer = null;

        connectionTimer?.Dispose();
        connectionTimer = null;

        StopPacing();
        StopBundling();
        StopChunkMeasuring();
        StopTransports();

        socket?.Close();
        socket = null;

        lock (otherClients)
            otherClients.Clear();

        Handshake?.EndClientExchange();
        ResetSessionState();

        server         = null;
        Id             = 0;
        joinPayload    = [];
        pendingConnection = null;

        Log.Info($"Disconnected ({reason}){(string.IsNullOrWhiteSpace(message) ? string.Empty : $": {message}")}");

        OnDisconnect?.Invoke(reason, message);
    }

    private void OpenSocket(AddressFamily family)
    {
        if (running) return;

        if (family == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6)
            throw new NotSupportedException("This machine has no IPv6 support, so an IPv6 server cannot be reached.");

        socket = new UdpClient(family);

        socket.Client.ReceiveBufferSize = 512 * 1024;
        socket.Client.SendBufferSize    = 512 * 1024;

        try
        {
            socket.Client.DontFragment = true;
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not disable client fragmentation, a measured chunk size may overshoot: {ex.Message}");
        }

        socket.Client.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, 0));

        running = true;

        Reliability = new ReliabilityManager(SendChunk, Config, peer => Pacer.Delay(peer));
        Reliability.Start();

        receiveThread = new Thread(ReceiveLoop)
        {
            IsBackground = true,
            Name         = "LatticeClientReceive"
        };

        receiveThread.Start();
    }

    private static IPAddress Resolve(string host)
    {
        if (IPAddress.TryParse(host, out var parsed)) return parsed;

        var addresses = Dns.GetHostAddresses(host);

        foreach (var address in addresses)
            if (address.AddressFamily == AddressFamily.InterNetwork) return address;

        return addresses.Length > 0
            ? addresses[0]
            : throw new ArgumentException($"Could not resolve {host}.", nameof(host));
    }

    private void ReceiveLoop()
    {
        if (socket == null) return;

        EndPoint remote = socket.Client.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPEndPoint(IPAddress.IPv6Any, 0)
            : new IPEndPoint(IPAddress.Any, 0);

        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(2048, Config.MaxChunkSize));

        try
        {
            while (running)
            {
                try
                {
                    var received = socket.Client.ReceiveFrom(buffer, ref remote);

                    if (received > 0)
                        ProcessChunk(buffer, received, (IPEndPoint)remote);
                }
                catch (SocketException ex)
                {
                    if (!running) break;

                    if (ex.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        Log.Warn("Nothing answered at the server address; check the IP address, the port and your firewall settings.");
                        continue;
                    }

                    if (ex.SocketErrorCode == SocketError.Interrupted) continue;

                    Complain($"Client receive failed: {ex}");
                    Thread.Sleep(ReceivePause);
                }
                catch (Exception ex)
                {
                    if (!running) break;

                    Complain($"Client receive failed: {ex}");
                    Thread.Sleep(ReceivePause);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}