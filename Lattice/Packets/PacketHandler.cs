using Lattice.Logging;

namespace Lattice.Packets;

public interface IPacketHandler
{
    void Invoke(PacketReader reader, PacketContext context);
}

public abstract class PacketHandler<T> : IPacketHandler where T : IPacket, new()
{
    public void Invoke(PacketReader reader, PacketContext context)
    {
        var packet = reader.ReadPacket<T>();

        bool relay;

        try
        {
            relay = Handle(packet, context);
        }
        catch (Exception ex)
        {
            Log.Error($"The handler for {typeof(T).Name} threw: {ex}");
            return;
        }

        if (relay && context.Server is { } server)
            server.SendToAllExcept(packet, context.Sender);
    }

    protected abstract bool Handle(T packet, PacketContext context);
}

public sealed class DelegatePacketHandler<T> : PacketHandler<T> where T : IPacket, new()
{
    private readonly Func<T, PacketContext, bool> handle;

    public DelegatePacketHandler(Func<T, PacketContext, bool> handle)
        => this.handle = handle ?? throw new ArgumentNullException(nameof(handle));

    protected override bool Handle(T packet, PacketContext context) => handle(packet, context);
}