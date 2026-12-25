using Lattice.Configuration;
using Lattice.Dispatch;
using Lattice.Logging;
using Lattice.Packets.Session;
using Lattice.Packets.System;
using Lattice.Packets;
using Lattice.Transport.Security;
using Lattice.Transport;
using Lattice.Utils;
using System.Buffers;
using System.Net;

namespace Lattice;

public abstract class NetBase : IDisposable
{
    private readonly ChunkAssembler assembler;
    private readonly DatagramBundler bundler = new(PacketFormat.TypeBytes);
    private Timer? bundleTimer;

    private readonly PacketDeduplication deduplication = new();

    internal readonly PacketRouter Router;
    internal readonly SessionSecurity? Security;
    internal readonly Handshake? Handshake;
    internal readonly ChunkSizeFinder ChunkSizes;
    internal readonly SendPacer Pacer;

    private volatile ITransport[] transports = [];
    private readonly List<Thread> transportThreads = [];

    private Timer? chunkMeasureTimer;
    private volatile bool transportsRunning;

    internal ReliabilityManager? Reliability;

    public NetworkConfiguration Config { get; }

    public abstract bool IsRunning { get; }

    protected NetBase(NetworkConfiguration? config)
    {
        Config = config ?? new NetworkConfiguration();
        Config.ValidateNetworkConfig();

        Log.Use(Config.Logger);
        PacketFormat.Use(Config.TypeWidth);

        assembler  = new ChunkAssembler(Config);
        Router     = new PacketRouter();
        ChunkSizes = new ChunkSizeFinder(Config.MaxChunkSize, Config.MeasureChunkSize, Config.ChunkMeasureInterval,
            Config.ChunkRemeasureInterval);
        Pacer      = new SendPacer(PaceFor);

        if (Config.IsEncrypted)
        {
            Security  = new SessionSecurity();
            Handshake = new Handshake(Security, Config);
        }
    }

    public void RegisterHandler<T>(ushort packetType, Func<T, PacketContext, bool> handle) where T : IPacket, new()
    {
        var packet = new T();

        PacketRegistry.Register(packetType, packet.Reliability, packet.Channel, typeof(T));
        Router.Register(packetType, new DelegatePacketHandler<T>(handle));
    }

    public void RegisterHandler(ushort packetType, IPacketHandler handler) => Router.Register(packetType, handler);

    public int Update(int maxActions = 0)
    {
        Flush();

        return Config.Dispatcher is QueuedDispatcher queued ? queued.Drain(maxActions) : 0;
    }

    public void Flush() => bundler.FlushAll(EmitDatagram);

    private void EmitDatagram(ArraySegment<byte> datagram, IPEndPoint endPoint)
        => RouteNow(datagram, endPoint, PacketReliability.Unreliable);

    public abstract void Dispose();

    private protected abstract void SendRaw(ArraySegment<byte> data, IPEndPoint endPoint);

    private protected abstract void HandleSystemPacket(SystemPacketType type, PacketReader reader, IPEndPoint from);

    private protected abstract PacketContext BuildContext(IPEndPoint from, ushort typeId);

    private protected virtual bool Accepts(IPEndPoint from, bool isSystem) => true;

    private protected virtual void Heard(IPEndPoint from) { }

    public IReadOnlyList<ITransport> Transports => transports;

    public void AddTransport(ITransport transport)
    {
        if (transports.Any(other => other.Id == transport.Id))
            throw new ArgumentException($"A transport with id {transport.Id} was already added.", nameof(transport));

        if (!transport.IsAvailable)
        {
            Log.Info($"{transport.Name} is not available, so it was not added.");
            return;
        }

        transport.Start();
        transports = [.. transports, transport];

        transportsRunning = true;

        var thread = new Thread(() => ReceiveFrom(transport))
        {
            IsBackground = true,
            Name         = $"Lattice{transport.Name}Receive"
        };

        transportThreads.Add(thread);
        thread.Start();

        Log.Info($"{transport.Name} added.");
    }

    public void RemoveTransport(ITransport transport)
    {
        if (Array.IndexOf(transports, transport) < 0) return;

        transports = transports.Where(other => other != transport).ToArray();

        try
        {
            transport.Dispose();
        }
        catch (Exception ex)
        {
            Log.Debug($"{transport.Name} did not shut down cleanly: {ex.Message}");
        }

        Log.Info($"{transport.Name} removed.");
    }

    internal ITransport? OwnerOf(IPEndPoint endPoint)
    {
        if (!SyntheticAddress.IsSynthetic(endPoint.Address)) return null;

        foreach (var transport in transports)
        {
            if (transport.Owns(endPoint)) return transport;
        }

        return null;
    }

    private protected void Route(ArraySegment<byte> data, IPEndPoint endPoint, PacketReliability reliability)
    {
        if (reliability.HasFlag(PacketReliability.Reliable))
        {
            if (Pacer.TryHold(data, endPoint, reliability)) return;
        }
        else
            Pacer.Charge(endPoint, data.Count);

        if (!Config.BundlePackets || bundleTimer == null)
        {
            RouteNow(data, endPoint, reliability);
            return;
        }

        if (reliability.HasFlag(PacketReliability.Reliable))
        {
            bundler.Flush(endPoint, EmitDatagram);
            RouteNow(data, endPoint, reliability);
            return;
        }

        var carrier = OwnerOf(endPoint);

        if (data.Count > Config.BundleMaxChunk || (carrier != null && carrier is not RelayTransport))
        {
            bundler.Flush(endPoint, EmitDatagram);
            RouteNow(data, endPoint, reliability);
            return;
        }

        bundler.Add(endPoint, data, ChunkSizeFor(endPoint), EmitDatagram);
    }

    private void SendPaced(ArraySegment<byte> data, IPEndPoint endPoint, PacketReliability reliability)
    {
        if (Config.BundlePackets && bundleTimer != null)
            bundler.Flush(endPoint, EmitDatagram);

        RouteNow(data, endPoint, reliability);
    }

    private PaceLimit? PaceFor(IPEndPoint endPoint)
    {
        var carrier = OwnerOf(endPoint);

        if (carrier == null)
        {
            return Config.PacingBytesPerSecond > 0
                ? new PaceLimit(endPoint, Config.PacingBytesPerSecond, Config.PacingBurstBytes)
                : null;
        }

        if (carrier is not RelayTransport relay) return null;

        var rate = relay.SessionBytesPerSecond > 0
            ? (long)(relay.SessionBytesPerSecond * Config.RelayPacingShare)
            : Config.RelayPacingFallback;

        return rate > 0 ? new PaceLimit(relay, rate, Config.PacingBurstBytes) : null;
    }

    private protected void StartPacing() => Pacer.Start(SendPaced);

    private protected void StopPacing() => Pacer.Stop();

    private void RouteNow(ArraySegment<byte> data, IPEndPoint endPoint, PacketReliability reliability)
    {
        var transport = OwnerOf(endPoint);

        if (transport == null)
        {
            try
            {
                SendRaw(data, endPoint);
            }
            catch (Exception ex)
            {
                Complain($"Could not send to {endPoint}: {ex.Message}");
            }

            return;
        }

        try
        {
            transport.Send(data, endPoint, reliability);
        }
        catch (Exception ex)
        {
            Log.Error($"{transport.Name} could not send to {transport.Describe(endPoint)}: {ex.Message}");
        }
    }

    private static readonly TimeSpan ComplaintInterval = TimeSpan.FromSeconds(5);

    private long nextComplaint;

    private protected void Complain(string message)
    {
        var now = DateTime.UtcNow.Ticks;
        var next = Interlocked.Read(ref nextComplaint);

        if (now < next || Interlocked.CompareExchange(ref nextComplaint, now + ComplaintInterval.Ticks, next) != next) return;

        Log.Warn(message);
    }

    private protected const int ReceivePause = 20;

    private protected void SendChunk(ArraySegment<byte> data, IPEndPoint endPoint)
        => Route(data, endPoint, PacketReliability.Reliable);

    private void ReceiveFrom(ITransport transport)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Math.Max(2048, Config.MaxChunkSize));

        try
        {
            while (transportsRunning && Array.IndexOf(transports, transport) >= 0)
            {
                try
                {
                    var received = transport.Receive(buffer, out var from);

                    if (received > 0)
                    {
                        Heard(from);
                        ProcessChunk(buffer, received, from, transport);
                    }
                }
                catch (Exception ex)
                {
                    if (transportsRunning && Array.IndexOf(transports, transport) >= 0)
                        Log.Error($"{transport.Name} receive failed: {ex}");
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private protected void StopTransports()
    {
        transportsRunning = false;

        foreach (var transport in transports)
        {
            try
            {
                transport.Dispose();
            }
            catch (Exception ex)
            {
                Log.Debug($"{transport.Name} did not shut down cleanly: {ex.Message}");
            }
        }

        transports = [];
        transportThreads.Clear();
    }

    private protected void SendPacket<T>(T packet, IPEndPoint endPoint, bool isSystem = false,
        int chunkSize = 0) where T : IPacket
    {
        using var writer = PacketWriter.Borrow();

        writer.WritePacket(packet);

        SendPayload(writer.ToSpan(), endPoint, packet.Reliability, packet.Channel, isSystem, chunkSize);
    }

    private protected void SendPayload(ReadOnlySpan<byte> payload, IPEndPoint endPoint,
        PacketReliability reliability, NetworkChannel channel, bool isSystem, int chunkSize = 0)
    {
        if (!IsRunning)
        {
            Log.Warn("Cannot send: this peer is not running.");
            return;
        }

        try
        {
            var typeId = PacketSplitter.ReadTypeId(payload);

            ushort sequenceNumber = 0;

            if (reliability.HasFlag(PacketReliability.Ordered))
                sequenceNumber = Reliability?.GetNextSequenceNumber(channel, typeId, isSystem, endPoint) ?? 0;

            var size = chunkSize > 0 ? chunkSize : ChunkSizeFor(endPoint);

            var split = PacketSplitter.Split(payload, reliability, channel, sequenceNumber, isSystem, Config, Security,
                size, out var packetId);

            var carrier = OwnerOf(endPoint);

            var wire = 0;

            for (var i = 0; i < split.Count; i++)
                wire += split.Chunks[i].Count;

            if (reliability.HasFlag(PacketReliability.Reliable) && carrier is not { IsReliable: true })
            {
                var kept = payload.ToArray();
                var id = packetId;

                Reliability?.TrackPacket(split, endPoint, packetId, typeId, isSystem, reliability,
                    () => PacketSplitter.Split(kept, reliability, channel, sequenceNumber, isSystem, Config, Security,
                        size, out _, id), Pacer.Delay(endPoint, wire));
            }

            for (var i = 0; i < split.Count; i++)
                Route(split.Chunks[i], endPoint, reliability);

            if (!reliability.HasFlag(PacketReliability.Reliable) || carrier is { IsReliable: true })
                split.Dispose();

            Log.Trace($"Sent {payload.Length} bytes as {split.Count} chunk(s) of type {typeId} to {endPoint}.");
        }
        catch (Exception ex)
        {
            Log.Error($"Failed to send a packet to {endPoint}: {ex}");
        }
    }

    private int ChunkSizeFor(IPEndPoint endPoint)
    {
        var transport = OwnerOf(endPoint);

        return transport is { HasPathLimit: false } ? Config.MaxChunkSize : ChunkSizes.For(endPoint);
    }

    private protected void StartBundling()
    {
        if (!Config.BundlePackets) return;

        bundleTimer ??= new Timer(_ => Flush(), null, Config.BundleInterval, Config.BundleInterval);
    }

    private protected void StopBundling()
    {
        var timer = bundleTimer;

        bundleTimer = null;

        timer?.Dispose();

        bundler.FlushAll(EmitDatagram);
    }

    private protected void StartChunkMeasuring()
    {
        if (!Config.MeasureChunkSize) return;

        chunkMeasureTimer ??= new Timer(_ => ChunkSizes.Tick(DateTime.UtcNow, SendChunkTest), null,
            Config.ChunkMeasureInterval, Config.ChunkMeasureInterval);
    }

    private protected void StopChunkMeasuring()
    {
        chunkMeasureTimer?.Dispose();
        chunkMeasureTimer = null;

        ChunkSizes.Clear();
    }

    private void SendChunkTest(IPEndPoint destination, int chunkSize)
    {
        var overhead = PacketFormat.HeaderSizeFor(false) + (Security is { Ready: true } ? SessionSecurity.Overhead : 0);
        var padding  = chunkSize - overhead - PacketFormat.TypeBytes - sizeof(ushort);

        if (padding < 0) return;

        SendPacket(new ChunkTestPacket { Size = (ushort)chunkSize, Padding = padding }, destination, true, chunkSize);
    }

    private protected void ProcessChunk(byte[] data, int length, IPEndPoint from, ITransport? via = null,
        bool inBundle = false)
    {
        if (length > PacketFormat.TypeBytes && (data[PacketFormat.TypeBytes] & ChunkHeader.BundleFlag) != 0)
        {
            if (!inBundle) Unbundle(data, length, from, via);

            return;
        }

        if (via == null && SyntheticAddress.IsSynthetic(from.Address))
        {
            Log.Warn($"Dropped a chunk from {from}, which claimed an address only a transport can hold.");
            return;
        }

        if (!ChunkHeader.TryRead(data, length, out var header))
        {
            Log.Trace($"Dropped {length} bytes from {from} that were not a packet this peer knows.");
            return;
        }

        var wireLength = length - header.HeaderSize;

        if (Crc16.Compute(data, header.HeaderSize, wireLength) != header.Crc)
        {
            Log.Trace($"Dropped a corrupted chunk of type {header.TypeId} from {from}.");
            return;
        }

        if (!Accepts(from, header.IsSystem)) return;

        if (!ChunkAssembler.TryOpenBody(data, header.HeaderSize, wireLength, header.IsEncrypted, from, Security,
                out var body, out var bodyOffset, out var bodyLength, out var rented))
        {
            return;
        }

        var reliable = header.Reliability.HasFlag(PacketReliability.Reliable) && via is not { IsReliable: true };
        var key = new PacketKey(header.TypeId, header.IsSystem, header.PacketId, from);

        PacketReader reader;
        bool complete;

        try
        {
            if (header.ChunkCount == 1)
            {
                complete = assembler.TrySingle(header, body, bodyOffset, bodyLength, out reader);
            }
            else if (reliable && assembler.WasCompleted(key))
            {
                SendAck(from, header.PacketId, header.TypeId, header.IsSystem);
                return;
            }
            else
            {
                var chunk = ArrayPool<byte>.Shared.Rent(Math.Max(bodyLength, 1));
                body.AsSpan(bodyOffset, bodyLength).CopyTo(chunk);

                complete = assembler.TryMerge(header, chunk, bodyLength, from, reliable, out reader, out var report);

                if (report != null) SendChunkAck(from, header, report);
            }
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }

        if (!complete) return;

        if (header.IsSystem && header.TypeId == (ushort)SystemPacketType.Acknowledge)
        {
            try
            {
                var ack = reader.ReadPacket<AckPacket>();
                Reliability?.HandleAck(from, ack.PacketId, ack.OriginalType, ack.OriginalIsSystem);
            }
            finally
            {
                PacketReader.Return(reader);
            }

            return;
        }

        if (header.IsSystem && header.TypeId == (ushort)SystemPacketType.ChunkAcknowledge)
        {
            try
            {
                var progress = reader.ReadPacket<ChunkAckPacket>();
                Reliability?.HandleChunkAck(from, progress.PacketId, progress.OriginalType, progress.OriginalIsSystem,
                    progress.ChunkCount, progress.Received);
            }
            finally
            {
                PacketReader.Return(reader);
            }

            return;
        }

        if (header.IsSystem && header.TypeId is (ushort)SystemPacketType.ChunkTest or (ushort)SystemPacketType.ChunkTestAck)
        {
            try
            {
                if (header.TypeId == (ushort)SystemPacketType.ChunkTest)
                    SendPacket(new ChunkTestAckPacket { Size = reader.ReadPacket<ChunkTestPacket>().Size }, from, true);
                else
                    ChunkSizes.OnAccepted(from, reader.ReadPacket<ChunkTestAckPacket>().Size);
            }
            finally
            {
                PacketReader.Return(reader);
            }

            return;
        }

        var ordered = header.Reliability.HasFlag(PacketReliability.Ordered) && via is not { IsOrdered: true };

        if (!ordered)
        {
            if (reliable)
            {
                Acknowledge();

                if (deduplication.IsDuplicate(new PacketKey(header.TypeId, header.IsSystem, header.PacketId, from)))
                {
                    PacketReader.Return(reader);
                    Log.Trace($"Ignored a duplicate of type {header.TypeId} (id {header.PacketId}) from {from}.");

                    return;
                }
            }

            Dispatch(header, reader, from);
            return;
        }

        var captured = header;

        var decision = Reliability?.DecideOrdered(from, header.SequenceNumber, header.TypeId, header.IsSystem,
            header.Channel, header.Reliability, Replay) ?? OrderedDecision.Process;

        switch (decision)
        {
            case OrderedDecision.Process:
                if (reliable) Acknowledge();

                Dispatch(header, reader, from);

                if (header.Reliability == PacketReliability.ReliableOrdered)
                    Reliability?.ReleaseHeld(from, header.TypeId, header.IsSystem, header.Channel);

                return;

            case OrderedDecision.Held:
                if (reliable) Acknowledge();

                return;

            case OrderedDecision.Stale:
                if (reliable) Acknowledge();

                PacketReader.Return(reader);
                return;

            default:
                PacketReader.Return(reader);
                return;
        }

        void Replay() => Dispatch(captured, reader, from);

        void Acknowledge()
        {
            SendAck(from, header.PacketId, header.TypeId, header.IsSystem);

            if (header.ChunkCount > 1) assembler.MarkCompleted(key);
        }
    }

    private void Unbundle(byte[] data, int length, IPEndPoint from, ITransport? via)
    {
        var inner = ArrayPool<byte>.Shared.Rent(Math.Max(2048, Config.MaxChunkSize));

        try
        {
            var position = PacketFormat.TypeBytes + 1;

            while (position + DatagramBundler.PerChunkOverhead <= length)
            {
                var size = data[position] | (data[position + 1] << 8);

                position += DatagramBundler.PerChunkOverhead;

                if (size <= 0 || position + size > length || size > inner.Length) break;

                Buffer.BlockCopy(data, position, inner, 0, size);

                position += size;

                ProcessChunk(inner, size, from, via, true);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(inner);
        }
    }

    private void Dispatch(in ChunkHeader.Fields header, PacketReader reader, IPEndPoint from)
    {
        if (Config.Dispatcher is QueuedDispatcher queued)
        {
            queued.Enqueue(new PacketDelivery(this, header, reader, from));
            return;
        }

        var captured = header;

        Config.Dispatcher.Enqueue(() => Deliver(captured, reader, from));
    }

    internal void Deliver(in ChunkHeader.Fields header, PacketReader reader, IPEndPoint from)
    {
        try
        {
            if (header.IsSystem)
            {
                HandleSystemPacket((SystemPacketType)header.TypeId, reader, from);
                return;
            }

            if (Router.TryGet(header.TypeId, out var handler))
            {
                handler.Invoke(reader, BuildContext(from, header.TypeId));
                return;
            }

            Log.Warn($"No handler is registered for packet type {header.TypeId}.");
        }
        catch (Exception ex)
        {
            Log.Error($"Handling packet type {header.TypeId} from {from} threw: {ex}");
        }
        finally
        {
            PacketReader.Return(reader);
        }
    }

    private void SendAck(IPEndPoint to, ushort packetId, ushort packetType, bool isSystem)
    {
        var ack = new AckPacket
        {
            PacketId         = packetId,
            OriginalType     = packetType,
            OriginalIsSystem = isSystem
        };

        SendPacket(ack, to, true);
    }

    private void SendChunkAck(IPEndPoint to, in ChunkHeader.Fields header, byte[] received)
    {
        var progress = new ChunkAckPacket
        {
            PacketId         = header.PacketId,
            OriginalType     = header.TypeId,
            OriginalIsSystem = header.IsSystem,
            ChunkCount       = header.ChunkCount,
            Received         = received
        };

        SendPacket(progress, to, true);
    }

    private protected void ResetSessionState()
    {
        assembler.Clear();
        deduplication.Clear();

        Reliability?.Stop();
        Reliability = null;

        Security?.EndSession();
        Handshake?.Reset();

        (Config.Dispatcher as QueuedDispatcher)?.Clear();

        NetworkStringPool.Clear();
    }
}