using System.Net;
using System.Net.Sockets;

namespace Lattice.Transport;

public static class SyntheticAddress
{
    private const byte First = 0xFD;
    private const byte Second = 0x6C;

    private const int FixedPort = 1;

    public static IPEndPoint For(byte transport, ulong peer)
    {
        var bytes = new byte[16];

        bytes[0] = First;
        bytes[1] = Second;
        bytes[4] = transport;

        for (var i = 0; i < 8; i++)
            bytes[6 + i] = (byte)(peer >> (56 - (i * 8)));

        return new IPEndPoint(new IPAddress(bytes), FixedPort);
    }

    public static bool IsSynthetic(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;

        var bytes = address.GetAddressBytes();

        return bytes.Length == 16 && bytes[0] == First && bytes[1] == Second && bytes[2] == 0 && bytes[3] == 0;
    }

    public static bool TryRead(IPAddress address, out byte transport, out ulong peer)
    {
        transport = 0;
        peer = 0;

        if (!IsSynthetic(address)) return false;

        var bytes = address.GetAddressBytes();

        transport = bytes[4];

        for (var i = 0; i < 8; i++)
            peer = (peer << 8) | bytes[6 + i];

        return true;
    }
}