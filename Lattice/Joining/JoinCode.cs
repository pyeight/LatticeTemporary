using System.Net;
using System.Text;
using Lattice.Utils;

namespace Lattice.Joining;

public static class JoinCode
{
    private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const int Version = 1;
    private const int GroupSize = 4;

    public static string From(JoinTarget target)
    {
        var payload = target.Kind switch
        {
            JoinKind.Direct     => DirectBytes(target.Address),
            JoinKind.Steam      => BitConverter.GetBytes(target.SteamId),
            JoinKind.Relay      => FromHex(target.Id),
            JoinKind.Stream     => FromHex(target.Id),
            JoinKind.Registered => FromHex(target.Id),
            _                   => throw new ArgumentException("There is nothing in this target to write a code for.", nameof(target))
        };

        var body = new byte[payload.Length + 1];

        body[0] = (byte)((Version << 4) | (byte)target.Kind);
        payload.CopyTo(body, 1);

        var full = new byte[body.Length + 1];

        body.CopyTo(full, 0);
        full[^1] = Checksum(body);

        return Group(Encode(full));
    }

    private static byte[] DirectBytes(IPEndPoint? endPoint)
    {
        if (endPoint == null)
            throw new ArgumentException("A direct code needs an address.", nameof(endPoint));

        var address = endPoint.Address.MapToIPv4Compatible();
        var bytes   = new byte[address.Length + 2];

        address.CopyTo(bytes, 0);

        bytes[^2] = (byte)endPoint.Port;
        bytes[^1] = (byte)(endPoint.Port >> 8);

        return bytes;
    }

    private static byte[] MapToIPv4Compatible(this IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        return address.GetAddressBytes();
    }

    private static byte Checksum(ReadOnlySpan<byte> body)
    {
        var crc = Crc16.Compute(body);

        return (byte)((crc >> 8) ^ (crc & 0xFF));
    }

    private static string Encode(byte[] data)
    {
        var text   = new StringBuilder((data.Length * 8 / 5) + 1);
        var buffer = 0;
        var bits   = 0;

        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits  += 8;

            while (bits >= 5)
            {
                text.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
            text.Append(Alphabet[(buffer << (5 - bits)) & 31]);

        return text.ToString();
    }

    private static string Group(string code)
    {
        var text = new StringBuilder(code.Length + (code.Length / GroupSize));

        for (var i = 0; i < code.Length; i++)
        {
            if (i > 0 && i % GroupSize == 0)
                text.Append('-');

            text.Append(code[i]);
        }

        return text.ToString();
    }

    private static byte[] FromHex(string text)
    {
        if (text.Length % 2 != 0)
            throw new ArgumentException("An identifier has to be an even number of hex characters.", nameof(text));

        var bytes = new byte[text.Length / 2];

        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = Convert.ToByte(text.Substring(i * 2, 2), 16);

        return bytes;
    }
}