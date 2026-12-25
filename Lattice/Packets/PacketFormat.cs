using Lattice.Configuration;

namespace Lattice.Packets;

public static class PacketFormat
{
    private static bool locked;

    public static PacketTypeWidth Width { get; private set; } = PacketTypeWidth.Byte;

    public static int TypeBytes { get; private set; } = 1;

    public static ushort MaxTypeId => TypeBytes == 2 ? ushort.MaxValue : byte.MaxValue;

    public static int BaseHeaderSize => TypeBytes + 11;

    internal const int MetaBytes = 2;

    internal static void Use(PacketTypeWidth width)
    {
        if (locked && width != Width)
            throw new InvalidOperationException(
                $"The packet type width is already fixed at {Width} for this process; a second peer cannot use {width}.");

        Width     = width;
        TypeBytes = (int)width;
        locked    = true;
    }

    internal static int HeaderSizeFor(bool carriesMeta) => BaseHeaderSize + (carriesMeta ? MetaBytes : 0);
}