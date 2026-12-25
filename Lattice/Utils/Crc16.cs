namespace Lattice.Utils;

internal static class Crc16
{
    internal static ushort Compute(byte[] data, int offset, int length)
    {
        ushort crc = 0x0000;

        for (var i = offset; i < offset + length; i++)
        {
            crc ^= (ushort)(data[i] << 8);

            for (var j = 0; j < 8; j++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x8005) : (ushort)(crc << 1);
        }

        return crc;
    }

    internal static ushort Compute(ReadOnlySpan<byte> data)
    {
        ushort crc = 0x0000;

        foreach (var value in data)
        {
            crc ^= (ushort)(value << 8);

            for (var j = 0; j < 8; j++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x8005) : (ushort)(crc << 1);
        }

        return crc;
    }
}