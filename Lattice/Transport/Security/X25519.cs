using System.Numerics;
using System.Security.Cryptography;

namespace Lattice.Transport.Security;

internal sealed class X25519KeyPair : IDisposable
{
    internal byte[] PrivateKey { get; }

    internal byte[] PublicKey { get; }

    internal X25519KeyPair()
    {
        PrivateKey = X25519.CreatePrivateKey();
        PublicKey  = X25519.PublicKeyFor(PrivateKey);
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(PrivateKey);
}

internal static class X25519
{
    internal const int KeyBytes = 32;

    private static readonly BigInteger P = (BigInteger.One << 255) - 19;

    private static readonly BigInteger A24 = 121665;

    private static readonly byte[] BasePoint =
    {
        9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0
    };

    internal static byte[] CreatePrivateKey()
    {
        var scalar = new byte[KeyBytes];

        using (var rng = RandomNumberGenerator.Create())
            rng.GetBytes(scalar);

        Clamp(scalar);

        return scalar;
    }

    internal static byte[] PublicKeyFor(byte[] privateKey) => ScalarMult(privateKey, BasePoint);

    internal static byte[]? Agree(byte[] privateKey, byte[] theirPublicKey)
    {
        if (theirPublicKey.Length != KeyBytes) return null;

        var shared = ScalarMult(privateKey, theirPublicKey);

        return IsZero(shared) ? null : shared;
    }

    internal static byte[] ScalarMult(byte[] scalar, byte[] uCoordinate)
    {
        var k = new byte[KeyBytes];
        Array.Copy(scalar, k, KeyBytes);
        Clamp(k);

        var u = new byte[KeyBytes];
        Array.Copy(uCoordinate, u, KeyBytes);

        u[KeyBytes - 1] &= 0x7F;

        var x1 = Decode(u);
        var scalarValue = Decode(k);

        BigInteger x2 = BigInteger.One, z2 = BigInteger.Zero;
        BigInteger x3 = x1, z3 = BigInteger.One;

        var swap = 0;

        for (var t = 254; t >= 0; t--)
        {
            var bit = (int)((scalarValue >> t) & BigInteger.One);

            swap ^= bit;
            ConditionalSwap(swap, ref x2, ref x3);
            ConditionalSwap(swap, ref z2, ref z3);
            swap = bit;

            var a = Mod(x2 + z2);
            var aa = Mod(a * a);
            var b = Mod(x2 - z2);
            var bb = Mod(b * b);
            var e = Mod(aa - bb);
            var c = Mod(x3 + z3);
            var d = Mod(x3 - z3);
            var da = Mod(d * a);
            var cb = Mod(c * b);

            x3 = Mod(Mod(da + cb) * Mod(da + cb));
            z3 = Mod(x1 * Mod(Mod(da - cb) * Mod(da - cb)));
            x2 = Mod(aa * bb);
            z2 = Mod(e * Mod(aa + Mod(A24 * e)));
        }

        ConditionalSwap(swap, ref x2, ref x3);
        ConditionalSwap(swap, ref z2, ref z3);

        return Encode(Mod(x2 * Invert(z2)));
    }

    private static void Clamp(byte[] scalar)
    {
        scalar[0]             &= 248;
        scalar[KeyBytes - 1]  &= 127;
        scalar[KeyBytes - 1]  |= 64;
    }

    private static void ConditionalSwap(int swap, ref BigInteger left, ref BigInteger right)
    {
        if (swap == 0) return;

        (left, right) = (right, left);
    }

    private static BigInteger Mod(BigInteger value)
    {
        var reduced = value % P;

        return reduced.Sign < 0 ? reduced + P : reduced;
    }

    private static BigInteger Invert(BigInteger value) => BigInteger.ModPow(value, P - 2, P);

    private static BigInteger Decode(byte[] bytes)
    {
        var padded = new byte[KeyBytes + 1];

        Array.Copy(bytes, padded, KeyBytes);

        return new BigInteger(padded);
    }

    private static byte[] Encode(BigInteger value)
    {
        var bytes = new byte[KeyBytes];
        var source = value.ToByteArray();

        Array.Copy(source, 0, bytes, 0, Math.Min(source.Length, KeyBytes));

        return bytes;
    }

    private static bool IsZero(byte[] value)
    {
        var accumulated = 0;

        foreach (var b in value)
            accumulated |= b;

        return accumulated == 0;
    }
}