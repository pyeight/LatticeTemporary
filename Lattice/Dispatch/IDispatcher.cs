using System.Collections.Concurrent;
using Lattice.Transport;

namespace Lattice.Dispatch;

public interface IDispatcher
{
    void Enqueue(Action action);
}

public sealed class ImmediateDispatcher : IDispatcher
{
    public static readonly ImmediateDispatcher Instance = new();

    private ImmediateDispatcher() { }

    public void Enqueue(Action action) => action();
}

public sealed class QueuedDispatcher : IDispatcher
{
    private readonly ConcurrentQueue<Action> queue = new();

    private readonly ConcurrentQueue<PacketDelivery> deliveries = new();

    public void Enqueue(Action action) => queue.Enqueue(action);

    internal void Enqueue(in PacketDelivery delivery) => deliveries.Enqueue(delivery);

    public int Drain(int maxActions = 0)
    {
        var ran = 0;

        while ((maxActions <= 0 || ran < maxActions) && deliveries.TryDequeue(out var delivery))
        {
            delivery.Run();
            ran++;
        }

        while ((maxActions <= 0 || ran < maxActions) && queue.TryDequeue(out var action))
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Logging.Log.Error($"A dispatched action threw: {ex}");
            }

            ran++;
        }

        return ran;
    }

    public void Clear()
    {
        while (queue.TryDequeue(out _)) { }

        while (deliveries.TryDequeue(out var delivery))
            delivery.Discard();
    }
}