using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using Lattice.Configuration;
using Lattice.Packets;
using Lattice.Packets.Session;
using Lattice.Logging;
using Lattice.Utils;

namespace Lattice.Transport;

internal enum OrderedDecision
{
    Process,

    Held,

    Stale,

    Refused
}

internal sealed class ReliabilityManager
{
    private sealed class PendingPacket : IRecyclable
    {
        public SplitResult SplitData;
        public Func<SplitResult>? Rebuild;
        public IPEndPoint Destination = null!;
        public ushort PacketId;
        public ushort PacketType;
        public DateTime FirstSendTime;
        public DateTime LastSendTime;
        public DateTime LastProgressTime;
        public TimeSpan Timeout;
        public int SendCount;
        public int StalledSends;

        public bool[]? Acked;
        public int AckedCount;

        public bool IsRecycled { get; set; }

        private void Initialize(SplitResult splitData, IPEndPoint destination, ushort packetId,
            ushort packetType, TimeSpan timeout, TimeSpan queued)
        {
            SplitData   = splitData;
            Destination = destination;
            PacketId    = packetId;
            PacketType  = packetType;
            Timeout     = timeout;

            FirstSendTime    = DateTime.UtcNow;
            LastSendTime     = FirstSendTime + queued;
            LastProgressTime = LastSendTime;
            SendCount        = 1;
            StalledSends     = 0;
            Acked            = null;
            AckedCount       = 0;
        }

        public void Recycle()
        {
            SplitData.Dispose();
            Rebuild = null;
            Destination = null!;
            Acked = null;
        }

        public void Dispose() => Return(this);

        public static PendingPacket Borrow(SplitResult splitData, IPEndPoint destination,
            ushort packetId, ushort packetType, TimeSpan timeout, TimeSpan queued)
        {
            var packet = RecyclePool<PendingPacket>.Borrow();
            packet.Initialize(splitData, destination, packetId, packetType, timeout, queued);
            return packet;
        }

        public static void Return(PendingPacket packet)
        {
            lock (packet)
                RecyclePool<PendingPacket>.Return(packet);
        }
    }

    private readonly ConcurrentDictionary<PacketKey, PendingPacket> pendingPackets = new();
    private readonly ConcurrentDictionary<ChannelKey, ushort> lastProcessedSequence = new();
    private readonly ConcurrentDictionary<ChannelKey, int> sequenceNumbersByChannel = new();
    private readonly ConcurrentDictionary<ChannelKey, SortedDictionary<ushort, Action>> reorderBuffers = new();
    private readonly ConcurrentDictionary<ChannelKey, object> reorderLocks = new();
    private readonly ConcurrentQueue<PendingPacket> pendingDisposal = new();
    private readonly ConcurrentDictionary<IPEndPoint, PingEstimate> estimates = new();

    private readonly Action<ArraySegment<byte>, IPEndPoint> sendRawCallback;
    private readonly Func<IPEndPoint, TimeSpan>? queueDelay;

    private Thread? resendThread;
    private volatile bool isRunning;

    private readonly TimeSpan resendInterval;
    private readonly TimeSpan minResendInterval;
    private readonly TimeSpan maxResendInterval;
    private readonly TimeSpan maxRetryTime;

    private const int MaxResendAttempts = 64;
    private const int MaxReorderBufferSize = 256;

    public ReliabilityManager(Action<ArraySegment<byte>, IPEndPoint> sendRawCallback, NetworkConfiguration config,
        Func<IPEndPoint, TimeSpan>? queueDelay = null)
    {
        this.sendRawCallback = sendRawCallback;
        this.queueDelay      = queueDelay;

        resendInterval    = config.ResendInterval;
        minResendInterval = config.MinResendInterval;
        maxResendInterval = config.MaxResendInterval;
        maxRetryTime      = config.ReliableRetryTime;
    }

    public void Start()
    {
        if (isRunning) return;

        isRunning = true;
        resendThread = new Thread(ResendLoop)
        {
            IsBackground = true,
            Name = "ReliabilityResendThread"
        };
        resendThread.Start();

        Log.Debug("ReliabilityManager started");
    }

    public void Stop()
    {
        if (!isRunning) return;

        isRunning = false;

        foreach (var packet in pendingPackets.Values)
            PendingPacket.Return(packet);

        pendingPackets.Clear();

        while (pendingDisposal.TryDequeue(out var leftover))
            PendingPacket.Return(leftover);

        lastProcessedSequence.Clear();
        sequenceNumbersByChannel.Clear();
        reorderBuffers.Clear();
        reorderLocks.Clear();
        estimates.Clear();

        Log.Debug("ReliabilityManager stopped");
    }

    public void TrackPacket(SplitResult splitData, IPEndPoint destination, ushort packetId,
        ushort packetType, bool isSystem, PacketReliability reliability, Func<SplitResult>? rebuild = null,
        TimeSpan queued = default)
    {
        if (!reliability.HasFlag(PacketReliability.Reliable)) return;

        var key = new PacketKey(packetType, isSystem, packetId, destination);
        var pending = PendingPacket.Borrow(splitData, destination, packetId, packetType,
            EstimateFor(destination).Timeout, queued);

        pending.Rebuild = rebuild;
        pendingPackets[key] = pending;
    }

    public void HandleAck(IPEndPoint sender, ushort packetId, ushort packetType, bool isSystem)
    {
        var key = new PacketKey(packetType, isSystem, packetId, sender);

        if (!pendingPackets.TryRemove(key, out var packet)) return;

        if (packet.SendCount == 1 && packet.LastSendTime == packet.FirstSendTime)
            EstimateFor(sender).Sample(DateTime.UtcNow - packet.FirstSendTime);

        Log.Trace(
            $"ACK received for packet {packetId} (type={packetType}) " +
            $"after {packet.SendCount} sends, " +
            $"latency={(DateTime.UtcNow - packet.FirstSendTime).TotalMilliseconds:F1}ms");

        pendingDisposal.Enqueue(packet);
    }

    public void HandleChunkAck(IPEndPoint sender, ushort packetId, ushort packetType, bool isSystem, ushort chunkCount,
        byte[] received)
    {
        var key = new PacketKey(packetType, isSystem, packetId, sender);

        if (!pendingPackets.TryGetValue(key, out var packet)) return;

        lock (packet)
        {
            if (packet.IsRecycled || packet.PacketId != packetId || !sender.Equals(packet.Destination)) return;

            var count = packet.SplitData.Count;

            if (count != chunkCount || count < 2 || received.Length < ChunkAckPacket.BitmapBytes(count)) return;

            packet.Acked ??= new bool[count];

            var before = packet.AckedCount;

            for (var i = 0; i < count; i++)
            {
                if (packet.Acked[i] || !ChunkAckPacket.Has(received, i)) continue;

                packet.Acked[i] = true;
                packet.AckedCount++;
            }

            if (packet.AckedCount == before) return;

            packet.LastProgressTime = DateTime.UtcNow;
            packet.StalledSends     = 0;
        }
    }

    public ushort GetNextSequenceNumber(NetworkChannel channel, ushort packetType, bool isSystem, IPEndPoint destination)
    {
        var key = new ChannelKey(destination, channel, packetType, isSystem);
        var seq = sequenceNumbersByChannel.AddOrUpdate(
            key,
            1,
            (_, current) => current >= ushort.MaxValue ? 1 : current + 1);

        return (ushort)seq;
    }

    internal OrderedDecision DecideOrdered(IPEndPoint sender, ushort sequenceNumber, ushort packetType,
        bool isSystem, NetworkChannel channel, PacketReliability reliability, Action? processAction = null)
    {
        var key     = new ChannelKey(sender, channel, packetType, isSystem);
        var lockObj = reorderLocks.GetOrAdd(key, _ => new object());

        lock (lockObj)
        {
            if (!lastProcessedSequence.TryGetValue(key, out var lastSequence))
            {
                if (reliability != PacketReliability.ReliableOrdered)
                {
                    lastProcessedSequence[key] = sequenceNumber;
                    return OrderedDecision.Process;
                }

                lastSequence = 0;
                lastProcessedSequence[key] = 0;
            }

            if (!IsSequenceNewer(sequenceNumber, lastSequence) && sequenceNumber != (ushort)(lastSequence + 1))
                return OrderedDecision.Stale;

            if (reliability == PacketReliability.Ordered)
            {
                lastProcessedSequence[key] = sequenceNumber;
                return OrderedDecision.Process;
            }

            var expectedSequence = (ushort)(lastSequence + 1);

            if (sequenceNumber == expectedSequence)
            {
                lastProcessedSequence[key] = sequenceNumber;
                return OrderedDecision.Process;
            }

            if (processAction == null)
                return OrderedDecision.Refused;

            var buffer = reorderBuffers.GetOrAdd(key, _ => new SortedDictionary<ushort, Action>());

            if (buffer.ContainsKey(sequenceNumber))
                return OrderedDecision.Stale;

            if (buffer.Count >= MaxReorderBufferSize)
            {
                Log.Trace(
                    $"Reorder buffer full, asking for seq={sequenceNumber} again later: " +
                    $"expected seq={expectedSequence}, type={packetType}, channel={channel}");

                return OrderedDecision.Refused;
            }

            buffer[sequenceNumber] = processAction;

            Log.Trace(
                $"Buffered out-of-order packet: expected seq={expectedSequence}, got seq={sequenceNumber}, " +
                $"type={packetType}, channel={channel}, buffer size={buffer.Count}");

            return OrderedDecision.Held;
        }
    }

    internal void ReleaseHeld(IPEndPoint sender, ushort packetType, bool isSystem, NetworkChannel channel)
    {
        var key = new ChannelKey(sender, channel, packetType, isSystem);

        if (!reorderLocks.TryGetValue(key, out var lockObj)) return;

        lock (lockObj)
            DrainReorderBuffer(key, lockObj);
    }

    private void DrainReorderBuffer(ChannelKey key, object lockObj)
    {
        if (!reorderBuffers.TryGetValue(key, out var buffer) || buffer.Count == 0)
            return;

        while (buffer.Count > 0)
        {
            var next = (ushort)(lastProcessedSequence[key] + 1);
            if (!buffer.TryGetValue(next, out var bufferedAction)) break;

            buffer.Remove(next);
            lastProcessedSequence[key] = next;

            Monitor.Exit(lockObj);
            try
            {
                bufferedAction();
            }
            finally
            {
                Monitor.Enter(lockObj);
            }
        }
    }

    private void ResendLoop()
    {
        while (isRunning)
        {
            try
            {
                var count = pendingPackets.Count;
                if (count == 0)
                {
                    DrainDisposalQueue();
                    Thread.Sleep(10);
                    continue;
                }

                var now           = DateTime.UtcNow;
                var keysToRemove  = ArrayPool<PacketKey>.Shared.Rent(count);
                var removeCount   = 0;

                foreach (var (key, packet) in pendingPackets)
                {
                    if (packet.IsRecycled) continue;

                    if (now - packet.LastProgressTime > maxRetryTime || packet.StalledSends >= MaxResendAttempts)
                    {
                        Log.Trace(
                            $"Packet {packet.PacketId} (type={packet.PacketType}) " +
                            $"failed after {packet.SendCount} attempts");
                        keysToRemove[removeCount++] = key;
                        continue;
                    }

                    if (now - packet.LastSendTime > packet.Timeout)
                        Resend(packet, now);
                }

                for (var i = 0; i < removeCount; i++)
                {
                    if (pendingPackets.TryRemove(keysToRemove[i], out var timedOutPacket))
                        PendingPacket.Return(timedOutPacket);
                }

                ArrayPool<PacketKey>.Shared.Return(keysToRemove);

                DrainDisposalQueue();

                Thread.Sleep(10);
            }
            catch (Exception ex)
            {
                Log.Error($"ResendLoop error: {ex}");

                Thread.Sleep(100);
            }
        }
    }

    private void Resend(PendingPacket packet, DateTime now)
    {
        lock (packet)
        {
            if (packet.IsRecycled) return;

            if (packet.Rebuild != null)
            {
                try
                {
                    var fresh = packet.Rebuild();

                    packet.SplitData.Dispose();
                    packet.SplitData = fresh;
                }
                catch (Exception ex)
                {
                    Log.Debug($"Could not build packet {packet.PacketId} again, resending the old bytes: {ex.Message}");
                }
            }

            var sent = 0;

            for (var i = 0; i < packet.SplitData.Count; i++)
            {
                if (packet.Acked?[i] == true) continue;

                sendRawCallback(packet.SplitData.Chunks[i], packet.Destination);
                sent++;
            }

            if (sent == 0 && packet.SplitData.Count > 0)
                sendRawCallback(packet.SplitData.Chunks[0], packet.Destination);

            packet.LastSendTime = now + (queueDelay?.Invoke(packet.Destination) ?? TimeSpan.Zero);
            packet.SendCount++;
            packet.StalledSends++;

            var backedOff = packet.Timeout + packet.Timeout;
            packet.Timeout = backedOff > maxResendInterval ? maxResendInterval : backedOff;

            if (packet.SendCount % 10 == 0)
            {
                Log.Trace(
                    $"Resending packet {packet.PacketId} " +
                    $"(type={packet.PacketType}) attempt #{packet.SendCount}, {sent} chunk(s)");
            }
        }
    }

    private void DrainDisposalQueue()
    {
        while (pendingDisposal.TryDequeue(out var packet))
            PendingPacket.Return(packet);
    }

    private static bool IsSequenceNewer(ushort s1, ushort s2)
    {
        return ((s1 > s2) && (s1 - s2 <= 32768)) ||
               ((s1 < s2) && (s2 - s1 > 32768));
    }

    public void SamplePing(IPEndPoint peer, TimeSpan rtt) => EstimateFor(peer).Sample(rtt);

    public void Forget(IPEndPoint peer)
    {
        estimates.TryRemove(peer, out _);

        foreach (var key in lastProcessedSequence.Keys.Where(k => k.IsFor(peer)).ToList())
            lastProcessedSequence.TryRemove(key, out _);

        foreach (var key in sequenceNumbersByChannel.Keys.Where(k => k.IsFor(peer)).ToList())
            sequenceNumbersByChannel.TryRemove(key, out _);

        foreach (var key in reorderBuffers.Keys.Where(k => k.IsFor(peer)).ToList())
            reorderBuffers.TryRemove(key, out _);

        foreach (var key in reorderLocks.Keys.Where(k => k.IsFor(peer)).ToList())
            reorderLocks.TryRemove(key, out _);

        foreach (var key in pendingPackets.Keys.Where(k => k.EndPoint.Equals(peer)).ToList())
        {
            if (pendingPackets.TryRemove(key, out var pending))
                PendingPacket.Return(pending);
        }
    }

    private PingEstimate EstimateFor(IPEndPoint peer)
        => estimates.GetOrAdd(peer, _ => new PingEstimate(resendInterval, minResendInterval, maxResendInterval));
}