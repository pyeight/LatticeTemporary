using System.Buffers;
using System.Net;
using Lattice.Logging;
using Lattice.Packets;

namespace Lattice.Transport;

internal readonly struct PaceLimit
{
    public readonly object Lane;
    public readonly long BytesPerSecond;
    public readonly int Burst;

    public PaceLimit(object lane, long bytesPerSecond, int burst)
    {
        Lane           = lane;
        BytesPerSecond = bytesPerSecond;
        Burst          = burst;
    }
}

internal sealed class SendPacer
{
    private readonly struct Held
    {
        public readonly byte[] Buffer;
        public readonly int Length;
        public readonly IPEndPoint To;
        public readonly PacketReliability Reliability;

        public Held(byte[] buffer, int length, IPEndPoint to, PacketReliability reliability)
        {
            Buffer      = buffer;
            Length      = length;
            To          = to;
            Reliability = reliability;
        }
    }

    private sealed class Lane
    {
        public readonly Queue<Held> Queue = new();
        public double Tokens;
        public long LastRefill = DateTime.UtcNow.Ticks;
        public long QueuedBytes;
        public long BytesPerSecond;
        public int Burst;

        public void Refill(long now, PaceLimit limit)
        {
            BytesPerSecond = limit.BytesPerSecond;
            Burst          = limit.Burst;

            var elapsed = (now - LastRefill) / (double)TimeSpan.TicksPerSecond;

            LastRefill = now;

            if (elapsed > 0) Tokens = Math.Min(Burst, Tokens + (elapsed * BytesPerSecond));
        }
    }

    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(5);

    private readonly Func<IPEndPoint, PaceLimit?> limitFor;
    private readonly Dictionary<object, Lane> lanes = new();
    private readonly object gate = new();

    private Action<ArraySegment<byte>, IPEndPoint, PacketReliability>? emit;
    private Timer? timer;
    private int draining;
    private int queuedChunks;

    internal SendPacer(Func<IPEndPoint, PaceLimit?> limitFor) => this.limitFor = limitFor;

    internal void Start(Action<ArraySegment<byte>, IPEndPoint, PacketReliability> send)
    {
        emit = send;
        timer ??= new Timer(_ => Drain(), null, TickInterval, TickInterval);
    }

    internal void Stop()
    {
        timer?.Dispose();
        timer = null;

        List<Held> rest;

        lock (gate)
        {
            rest = lanes.Values.SelectMany(lane => lane.Queue).ToList();
            lanes.Clear();
            queuedChunks = 0;
        }

        foreach (var held in rest)
            Emit(held);
    }

    internal bool TryHold(ArraySegment<byte> data, IPEndPoint to, PacketReliability reliability)
    {
        if (emit == null || limitFor(to) is not { } limit) return false;

        lock (gate)
        {
            var lane = LaneFor(limit);

            lane.Refill(DateTime.UtcNow.Ticks, limit);

            if (lane.Queue.Count == 0 && lane.Tokens >= data.Count)
            {
                lane.Tokens -= data.Count;
                return false;
            }

            var copy = ArrayPool<byte>.Shared.Rent(data.Count);

            Buffer.BlockCopy(data.Array!, data.Offset, copy, 0, data.Count);

            lane.Queue.Enqueue(new Held(copy, data.Count, to, reliability));
            lane.QueuedBytes += data.Count;
            queuedChunks++;

            return true;
        }
    }

    internal void Charge(IPEndPoint to, int bytes)
    {
        if (emit == null || limitFor(to) is not { } limit) return;

        lock (gate)
        {
            var lane = LaneFor(limit);

            lane.Refill(DateTime.UtcNow.Ticks, limit);

            lane.Tokens = Math.Max(-limit.Burst, lane.Tokens - bytes);
        }
    }

    internal TimeSpan Delay(IPEndPoint to, int extraBytes = 0)
    {
        if (emit == null || limitFor(to) is not { } limit || limit.BytesPerSecond <= 0) return TimeSpan.Zero;

        lock (gate)
        {
            if (!lanes.TryGetValue(limit.Lane, out var lane))
                return extraBytes > limit.Burst ? Seconds((extraBytes - limit.Burst) / (double)limit.BytesPerSecond) : TimeSpan.Zero;

            lane.Refill(DateTime.UtcNow.Ticks, limit);

            var waiting = lane.QueuedBytes + extraBytes - Math.Max(0, lane.Tokens);

            return waiting <= 0 ? TimeSpan.Zero : Seconds(waiting / (double)limit.BytesPerSecond);
        }
    }

    internal void Forget(IPEndPoint peer)
    {
        lock (gate)
        {
            foreach (var lane in lanes.Values)
            {
                if (lane.Queue.Count == 0) continue;

                var kept = new Queue<Held>(lane.Queue.Count);

                foreach (var held in lane.Queue)
                {
                    if (held.To.Equals(peer))
                    {
                        lane.QueuedBytes -= held.Length;
                        queuedChunks--;
                        ArrayPool<byte>.Shared.Return(held.Buffer);
                    }
                    else
                        kept.Enqueue(held);
                }

                lane.Queue.Clear();

                foreach (var held in kept)
                    lane.Queue.Enqueue(held);
            }

            lanes.Remove(peer);
        }
    }

    private Lane LaneFor(PaceLimit limit)
    {
        if (lanes.TryGetValue(limit.Lane, out var lane)) return lane;

        lane = new Lane { Tokens = limit.Burst };
        lanes[limit.Lane] = lane;

        return lane;
    }

    private void Drain()
    {
        if (Volatile.Read(ref queuedChunks) == 0 || Interlocked.Exchange(ref draining, 1) == 1) return;

        try
        {
            lock (gate)
            {
                var now = DateTime.UtcNow.Ticks;

                foreach (var lane in lanes.Values)
                {
                    if (lane.Queue.Count == 0) continue;

                    var limit = limitFor(lane.Queue.Peek().To) ?? new PaceLimit(lane, lane.BytesPerSecond, lane.Burst);

                    lane.Refill(now, limit);

                    while (lane.Queue.Count > 0 && lane.Tokens >= Math.Min(lane.Queue.Peek().Length, lane.Burst))
                    {
                        var held = lane.Queue.Dequeue();

                        lane.Tokens      -= held.Length;
                        lane.QueuedBytes -= held.Length;
                        queuedChunks--;

                        Emit(held);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error($"The send pacer failed: {ex}");
        }
        finally
        {
            Volatile.Write(ref draining, 0);
        }
    }

    private void Emit(Held held)
    {
        try
        {
            emit?.Invoke(new ArraySegment<byte>(held.Buffer, 0, held.Length), held.To, held.Reliability);
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not send a paced chunk to {held.To}: {ex.Message}");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(held.Buffer);
        }
    }

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromTicks((long)(seconds * TimeSpan.TicksPerSecond));
}