using Lattice.Configuration;
using Lattice.Joining;
using Lattice.Logging;
using Lattice.Packets.Session;
using Lattice.Packets.System;
using Lattice.Packets;
using Lattice.Transport.Security;
using Lattice.Transport;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Net;

namespace Lattice.Server;

public sealed class NetServer : NetBase
{
    private readonly ConcurrentDictionary<IPEndPoint, NetConnection> connections = new();
    private readonly ConnectCookies cookies = new();

    private UdpClient? socket;
    private Thread? receiveThread;
    private Timer? timeoutTimer;
    private PortMapping? mapping;
    private volatile bool running;
    private int nextConnectionId;

    public int Port { get; private set; }

    public override bool IsRunning => running;

    public IEnumerable<NetConnection> Connections => connections.Values;

    public bool AcceptingConnections { get; set; } = true;

    public string ProbeInfo { get; set; } = string.Empty;

    public event Action? OnStart;

    public event Action? OnStop;

    public event Action<ConnectionRequest>? OnConnectionRequested;

    public event Action<NetConnection>? OnClientConnected;

    public event Action<NetConnection, DisconnectReason>? OnClientDisconnected;

    public NetServer(NetworkConfiguration? config = null) : base(config) { }

    public void Start(int firstPort, int lastPort)
    {
        if (running)
            throw new InvalidOperationException("The server is already running.");

        var taken = new List<int>();

        for (var port = firstPort; port <= lastPort; port++)
        {
            if (TryBind(port)) break;

            taken.Add(port);
        }

        if (socket == null)
        {
            throw new InvalidOperationException(firstPort == lastPort
                ? $"Port {firstPort} is already in use."
                : $"Nothing between {firstPort} and {lastPort} was free: {string.Join(", ", taken)} are all taken.");
        }

        socket.Client.ReceiveBufferSize = 512 * 1024;
        socket.Client.SendBufferSize    = 512 * 1024;

        try
        {
            socket.Client.DontFragment = true;
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not ask for unfragmented sends, a measured chunk size may overshoot: {ex.Message}");
        }

        running = true;

        Reliability = new ReliabilityManager(SendChunk, Config, peer => Pacer.Delay(peer));
        Reliability.Start();

        Security?.StartSession();
        Handshake?.Reset();

        receiveThread = new Thread(ReceiveLoop)
        {
            IsBackground = true,
            Name         = "LatticeServerReceive"
        };

        receiveThread.Start();

        timeoutTimer = new Timer(_ => DropTimedOutClients(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        OnStart?.Invoke();
    }

    public void Close(string reason = "")
    {
        if (!running)
        {
            socket?.Close();
            socket = null;

            return;
        }

        try
        {
            SendToAll(new ServerClosePacket { Reason = reason }, true);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not tell the clients the server was closing: {ex.Message}");
        }

        foreach (var connection in connections.Values)
            Remove(connection, DisconnectReason.ServerClosed, false);

        running = false;

        timeoutTimer?.Dispose();
        timeoutTimer = null;

        mapping?.Dispose();
        mapping = null;

        StopPacing();
        StopBundling();
        StopChunkMeasuring();
        StopTransports();

        socket?.Close();
        socket = null;

        connections.Clear();
        cookies.Dispose();

        ResetSessionState();

        Log.Info("Server closed.");

        OnStop?.Invoke();
    }

    public bool Kick(NetConnection connection, string reason = "")
    {
        if (!connections.ContainsKey(connection.EndPoint)) return false;

        SendTo(connection, new KickPacket { Reason = reason }, true);
        Remove(connection, DisconnectReason.Kicked, true);

        Log.Info($"Kicked {connection}{(string.IsNullOrWhiteSpace(reason) ? string.Empty : $": {reason}")}");

        return true;
    }

    public void SendTo<T>(NetConnection connection, T packet) where T : IPacket => SendTo(connection, packet, false);

    public void SendToAll<T>(T packet) where T : IPacket => SendToAll(packet, false);

    public void SendTo<T>(IEnumerable<NetConnection> recipients, T packet) where T : IPacket
    {
        if (!running) return;

        using var writer = PacketWriter.Borrow();
        writer.WritePacket(packet);

        var payload = writer.ToSpan();

        foreach (var connection in recipients)
            SendPayload(payload, connection.EndPoint, packet.Reliability, packet.Channel, false);
    }

    public void SendToAllExcept<T>(T packet, NetConnection? except) where T : IPacket
    {
        if (!running) return;

        using var writer = PacketWriter.Borrow();
        writer.WritePacket(packet);

        var payload = writer.ToSpan();

        foreach (var connection in connections.Values)
        {
            if (connection == except) continue;

            SendPayload(payload, connection.EndPoint, packet.Reliability, packet.Channel, false);
        }
    }

    public override void Dispose() => Close("The host shut down.");

    private protected override void SendRaw(ArraySegment<byte> data, IPEndPoint endPoint)
    {
        if (data.Array != null)
            socket?.Client.SendTo(data.Array, data.Offset, data.Count, SocketFlags.None, endPoint);
    }

    private protected override PacketContext BuildContext(IPEndPoint from, ushort typeId)
        => new(this, this, null, connections.TryGetValue(from, out var connection) ? connection : null, from, typeId);

    private protected override bool Accepts(IPEndPoint from, bool isSystem)
        => isSystem || connections.ContainsKey(from);

    private protected override void HandleSystemPacket(SystemPacketType type, PacketReader reader, IPEndPoint from)
    {
        switch (type)
        {
            case SystemPacketType.Connect:
                OnConnect(reader.ReadPacket<ConnectPacket>(), from);
                break;

            case SystemPacketType.KeyExchangeAck:
                OnKeyExchangeAck(reader.ReadPacket<KeyExchangeAckPacket>(), from);
                break;

            case SystemPacketType.Disconnect:
                if (connections.TryGetValue(from, out var leaving))
                    Remove(leaving, DisconnectReason.ClientLeft, true);

                break;

            case SystemPacketType.Heartbeat:
                var heartbeat = reader.ReadPacket<HeartbeatPacket>();

                if (connections.TryGetValue(from, out var alive))
                    SendTo(alive, new HeartbeatAckPacket { SentTicks = heartbeat.SentTicks }, true);

                break;

            case SystemPacketType.Probe:
                var probe = reader.ReadPacket<ProbePacket>();

                if (probe.Fingerprint == Config.Identity.Fingerprint && probe.Padding.Length >= ProbePacket.PaddingBytes)
                {
                    SendPacketTo(new ProbeReplyPacket
                    {
                        Players    = connections.Count,
                        MaxPlayers = Config.MaxConnections,
                        Info       = Trim(ProbeInfo)
                    }, from);
                }

                break;

            default:
                Log.Debug($"The server ignored a {type} packet from {from}.");
                break;
        }
    }

    private void OnConnect(ConnectPacket packet, IPEndPoint from)
    {
        if (connections.ContainsKey(from))
        {
            return;
        }

        if (!AcceptingConnections)
        {
            Deny(from, DenyReason.NotAccepting, "The host is not accepting new players at the moment.");
            return;
        }

        if (connections.Count >= Config.MaxConnections)
        {
            Deny(from, DenyReason.ServerFull, $"The session is full, {Config.MaxConnections} of {Config.MaxConnections} players.");
            return;
        }

        var theirs = new SessionIdentity
        {
            Application = packet.Application,
            Game        = packet.Game,
            GameVersion = packet.GameVersion,
            Mod         = packet.Mod,
            ModVersion  = packet.ModVersion
        };

        switch (Config.Identity.Compare(theirs))
        {
            case IdentityMatch.DifferentApplication:
                Deny(from, DenyReason.WrongApplication, "This host is running on a different platform application.");
                return;

            case IdentityMatch.DifferentGame:
                Deny(from, DenyReason.WrongGame, $"This host is running {Config.Identity.Game}, not {Describe(packet.Game)}.");
                return;

            case IdentityMatch.DifferentGameVersion:
                Deny(from, DenyReason.WrongVersion,
                    $"This session is on {Config.Identity.Game} {Config.Identity.GameVersion}, you are on {Describe(packet.GameVersion)}.");
                return;

            case IdentityMatch.DifferentMod:
                Deny(from, DenyReason.WrongMod, $"This host is running {Describe(Config.Identity.Mod)}, not {Describe(packet.Mod)}.");
                return;

            case IdentityMatch.DifferentModVersion:
                Deny(from, DenyReason.WrongVersion,
                    $"This session is on {Config.Identity.Mod} {Config.Identity.ModVersion}, you are on {Describe(packet.ModVersion)}.");
                return;
        }

        if (packet.ProtocolVersion != Config.ProtocolVersion)
        {
            Deny(from, DenyReason.WrongVersion, packet.ProtocolVersion < Config.ProtocolVersion
                ? $"Your game is out of date: this session is on protocol {Config.ProtocolVersion}, you are on {packet.ProtocolVersion}."
                : $"This host is out of date: this session is on protocol {Config.ProtocolVersion}, you are on {packet.ProtocolVersion}.");
            return;
        }

        if (IPAddress.IsLoopback(from.Address) && !Config.AllowLoopback)
        {
            Deny(from, DenyReason.Rejected, "The host is not accepting connections from its own machine.");
            return;
        }

        if (!cookies.IsValid(from, packet.Cookie))
        {
            SendPacketTo(new ConnectChallengePacket { Cookie = cookies.Issue(from) }, from);
            return;
        }

        if (Handshake == null)
        {
            Vet(from, packet.Name, packet.Payload, response => Admit(from, packet.Name, response));

            return;
        }

        if (Config.Encryption == EncryptionMode.Authenticated && TooManyOffers(from.Address))
        {
            Deny(from, DenyReason.Rejected, "Too many password attempts. Try again in a minute.");
            return;
        }

        var offer = Handshake.OfferSession(from, packet.Name, packet.PublicKey);

        if (offer == null)
        {
            Deny(from, DenyReason.HandshakeFailed, "The key exchange failed. You may be using a different shared secret to the host.");
            return;
        }

        SendPacketTo(new KeyExchangePacket { PublicKey = offer.Value.PublicKey, WrappedSession = offer.Value.Wrapped }, from);
    }

    private const int OffersPerWindow = 5;
    private static readonly TimeSpan OfferWindow = TimeSpan.FromMinutes(1);

    private readonly Dictionary<IPAddress, Queue<DateTime>> offers = new();

    private bool TooManyOffers(IPAddress address)
    {
        lock (offers)
        {
            var now = DateTime.UtcNow;

            if (!offers.TryGetValue(address, out var times))
                offers[address] = times = new Queue<DateTime>();

            while (times.Count > 0 && now - times.Peek() > OfferWindow)
                times.Dequeue();

            if (times.Count >= OffersPerWindow) return true;

            times.Enqueue(now);

            if (offers.Count > 512)
            {
                foreach (var stale in offers.Where(x => x.Value.Count == 0 || now - x.Value.Peek() > OfferWindow).Select(x => x.Key).ToList())
                    offers.Remove(stale);
            }

            return false;
        }
    }

    private void OnKeyExchangeAck(KeyExchangeAckPacket packet, IPEndPoint from)
    {
        if (Handshake == null || !Handshake.TryFinish(from, out var name))
        {
            Log.Warn($"A key exchange acknowledgement arrived from {from} with nothing pending.");
            return;
        }

        Vet(from, name, packet.Payload, response => Admit(from, name, response));
    }

    private void Vet(IPEndPoint from, string name, byte[] payload, Action<byte[]> admit)
    {
        var request = new ConnectionRequest(from, name, payload);

        try
        {
            OnConnectionRequested?.Invoke(request);
        }
        catch (Exception ex)
        {
            Log.Error($"A connection request handler threw, so the join was refused: {ex}");
            request.Deny("The host could not answer the request.");
        }

        if (!request.IsDeferred)
        {
            Finish(request, from, admit);
            return;
        }

        var timer = new Timer(_ => request.Deny("The host took too long to answer."), null, Config.ConnectTimeout,
            Timeout.InfiniteTimeSpan);

        if (request.WhenDecided(() =>
            {
                timer.Dispose();
                Finish(request, from, admit);
            }))
        {
            timer.Dispose();
            Finish(request, from, admit);
        }
    }

    private void Finish(ConnectionRequest request, IPEndPoint from, Action<byte[]> admit)
    {
        if (request.IsDenied)
        {
            Deny(from, request.Reason, request.Message);
            return;
        }

        admit(request.ResponsePayload);
    }

    private bool TryBind(int port)
    {
        UdpClient? client = null;

        try
        {
            var dual = Config.EnableIPv6 && Socket.OSSupportsIPv6;

            client = new UdpClient(dual ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);

            if (dual)
                client.Client.DualMode = true;

            client.Client.ExclusiveAddressUse = true;

            client.Client.Bind(new IPEndPoint(dual ? IPAddress.IPv6Any : IPAddress.Any, port));

            socket = client;

            Log.Info(dual
                ? $"Server listening on port {port} (IPv6 and IPv4)."
                : $"Server listening on port {port} (IPv4).");

            Port = port;

            return true;
        }
        catch (SocketException ex)
        {
            Log.Debug($"Port {port} would not bind: {ex.SocketErrorCode}.");

            client?.Dispose();
            socket = null;

            return false;
        }
    }

    private static string Describe(string value) => string.IsNullOrEmpty(value) ? "nothing" : value;

    private void Admit(IPEndPoint from, string name, byte[] payload)
    {
        var connection = new NetConnection(NextConnectionId(), from, name);

        if (!connections.TryAdd(from, connection)) return;

        ChunkSizes.Begin(from);
        StartChunkMeasuring();
        StartBundling();
        StartPacing();

        var clients = new List<ClientInfo>(connections.Count);

        foreach (var other in connections.Values)
        {
            if (other != connection)
                clients.Add(new ClientInfo(other.Id, other.Name));
        }

        SendPacketTo(new ConnectApprovePacket
        {
            ConnectionId = connection.Id,
            Payload      = payload,
            Clients        = clients
        }, from);

        SendToAllExcept(new ClientJoinedPacket { Client = new ClientInfo(connection.Id, connection.Name) }, connection, true);

        Log.Info($"{connection} joined.");

        OnClientConnected?.Invoke(connection);
    }

    private void Deny(IPEndPoint from, DenyReason reason, string message)
    {
        Log.Info($"Refused a join from {from}: {reason} ({message})");

        SendPacketTo(new ConnectDenyPacket { Reason = reason, Message = message }, from);
        Handshake?.Forget(from);
    }

    private void Remove(NetConnection connection, DisconnectReason reason, bool announce)
    {
        if (!connections.TryRemove(connection.EndPoint, out _)) return;

        Handshake?.Forget(connection.EndPoint);
        ChunkSizes.Forget(connection.EndPoint);
        Reliability?.Forget(connection.EndPoint);
        Pacer.Forget(connection.EndPoint);

        if (announce)
            SendToAll(new ClientLeftPacket { Id = connection.Id, Reason = reason }, true);

        Log.Info($"{connection} left ({reason}).");

        OnClientDisconnected?.Invoke(connection, reason);
    }

    private void DropTimedOutClients()
    {
        if (!running) return;

        foreach (var connection in connections.Values)
        {
            if (connection.HasTimedOut(Config.ConnectionTimeout))
                Config.Dispatcher.Enqueue(() => Remove(connection, DisconnectReason.Timeout, true));
        }
    }

    private void SendTo<T>(NetConnection connection, T packet, bool isSystem) where T : IPacket
        => SendPacket(packet, connection.EndPoint, isSystem);

    private void SendPacketTo<T>(T packet, IPEndPoint endPoint) where T : IPacket => SendPacket(packet, endPoint, true);

    private void SendToAll<T>(T packet, bool isSystem) where T : IPacket
    {
        if (!running || connections.IsEmpty)
            return;

        using var writer = PacketWriter.Borrow();
        writer.WritePacket(packet);

        var payload = writer.ToSpan();

        foreach (var connection in connections.Values)
            SendPayload(payload, connection.EndPoint, packet.Reliability, packet.Channel, isSystem);
    }

    private void SendToAllExcept<T>(T packet, NetConnection? except, bool isSystem) where T : IPacket
    {
        if (!running) return;

        using var writer = PacketWriter.Borrow();
        writer.WritePacket(packet);

        var payload = writer.ToSpan();

        foreach (var connection in connections.Values)
        {
            if (connection == except) continue;

            SendPayload(payload, connection.EndPoint, packet.Reliability, packet.Channel, isSystem);
        }
    }

    private static string Trim(string info)
        => info.Length <= ProbeReplyPacket.MaxInfoBytes ? info : info[..ProbeReplyPacket.MaxInfoBytes];

    private uint NextConnectionId()
    {
        var id = Interlocked.Increment(ref nextConnectionId);

        return (uint)(id == 0 ? Interlocked.Increment(ref nextConnectionId) : id);
    }

    private protected override void Heard(IPEndPoint from)
    {
        if (connections.TryGetValue(from, out var connection))
            connection.Heard();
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

                    if (received <= 0) continue;

                    var from = (IPEndPoint)remote;

                    Heard(from);
                    ProcessChunk(buffer, received, from);
                }
                catch (SocketException ex)
                {
                    if (!running || ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.Interrupted) continue;

                    Complain($"Server receive failed: {ex}");
                    Thread.Sleep(ReceivePause);
                }
                catch (Exception ex)
                {
                    if (!running) continue;

                    Complain($"Server receive failed: {ex}");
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