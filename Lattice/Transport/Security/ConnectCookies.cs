using System.Net;
using System.Security.Cryptography;

namespace Lattice.Transport.Security;

internal sealed class ConnectCookies : IDisposable
{
    private static readonly TimeSpan SliceLength = TimeSpan.FromSeconds(30);

    internal const int CookieBytes = 16;

    private readonly HMACSHA256 mac;

    internal ConnectCookies()
    {
        var key = new byte[32];

        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(key);

        mac = new HMACSHA256(key);
    }

    internal byte[] Issue(IPEndPoint endPoint) => Compute(endPoint, CurrentSlice());

    internal bool IsValid(IPEndPoint endPoint, byte[]? cookie)
    {
        if (cookie is not { Length: CookieBytes }) return false;

        var slice = CurrentSlice();

        return Matches(cookie, endPoint, slice) || Matches(cookie, endPoint, slice - 1);
    }

    public void Dispose() => mac.Dispose();

    private bool Matches(byte[] cookie, IPEndPoint endPoint, long slice)
        => CryptographicOperations.FixedTimeEquals(cookie, Compute(endPoint, slice));

    private byte[] Compute(IPEndPoint endPoint, long slice)
    {
        var address = endPoint.Address.GetAddressBytes();
        var input = new byte[address.Length + 2 + 8];

        address.CopyTo(input, 0);

        input[address.Length]     = (byte)endPoint.Port;
        input[address.Length + 1] = (byte)(endPoint.Port >> 8);

        for (var i = 0; i < 8; i++)
            input[address.Length + 2 + i] = (byte)(slice >> (i * 8));

        byte[] hash;

        lock (mac)
            hash = mac.ComputeHash(input);

        return hash[..CookieBytes];
    }

    private static long CurrentSlice() => DateTime.UtcNow.Ticks / SliceLength.Ticks;
}