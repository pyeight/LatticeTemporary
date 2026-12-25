namespace Lattice.Packets;

internal static class FloatBits
{
    internal static unsafe uint ToBits(float value) => *(uint*)&value;

    internal static unsafe ulong ToBits(double value) => *(ulong*)&value;

    internal static unsafe float ToFloat(uint bits) => *(float*)&bits;

    internal static unsafe double ToDouble(ulong bits) => *(double*)&bits;
}