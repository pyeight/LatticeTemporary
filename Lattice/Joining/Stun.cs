using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Lattice.Logging;

namespace Lattice.Joining;

public enum NatBehaviour : byte
{
    Unknown = 0,

    Open = 1,

    EndpointIndependent = 2,

    Symmetric = 3
}

public readonly struct StunReport
{
    internal StunReport(IPEndPoint? publicEndPoint, NatBehaviour behaviour, int answered)
    {
        PublicEndPoint = publicEndPoint;
        Behaviour      = behaviour;
        Answered       = answered;
    }

    public IPEndPoint? PublicEndPoint { get; }

    public NatBehaviour Behaviour { get; }

    public int Answered { get; }

    public bool CanBePunched => Behaviour is NatBehaviour.Open or NatBehaviour.EndpointIndependent;

    public override string ToString()
        => PublicEndPoint == null ? "nothing answered" : $"{PublicEndPoint} ({Behaviour})";
}

public static class Stun
{
    private const ushort BindingRequest = 0x0001;
    private const ushort BindingSuccess = 0x0101;
    private const uint Magic = 0x2112A442;

    private const ushort MappedAddress = 0x0001;
    private const ushort XorMappedAddress = 0x0020;

    public static readonly string[] PublicServers =
    [
        "stun.l.google.com:19302",
        "stun1.l.google.com:19302",
        "stun.cloudflare.com:3478"
    ];

    public static async Task<StunReport> Examine(int localPort = 0, TimeSpan? timeout = null, params string[] servers)
    {
        var wait = timeout ?? TimeSpan.FromSeconds(2);
        var asking = servers.Length > 0 ? servers : PublicServers;

        using var socket = new UdpClient(AddressFamily.InterNetwork);

        socket.Client.Bind(new IPEndPoint(IPAddress.Any, localPort));

        var seen = new List<IPEndPoint>();

        foreach (var server in asking)
        {
            var mapped = await Ask(socket, server, wait);

            if (mapped == null) continue;

            seen.Add(mapped);

            if (seen.Count == 2) break;
        }

        if (seen.Count == 0) return new StunReport(null, NatBehaviour.Unknown, 0);

        var local = (IPEndPoint)socket.Client.LocalEndPoint!;
        var behaviour = Classify(seen, local);

        Log.Debug($"The world sees this peer as {seen[0]} ({behaviour}).");

        return new StunReport(seen[0], behaviour, seen.Count);
    }

    private static NatBehaviour Classify(List<IPEndPoint> seen, IPEndPoint local)
    {
        if (seen.Count == 1)
            return seen[0].Port == local.Port ? NatBehaviour.EndpointIndependent : NatBehaviour.Unknown;

        if (seen[0].Port != seen[1].Port || !seen[0].Address.Equals(seen[1].Address))
            return NatBehaviour.Symmetric;

        return seen[0].Port == local.Port && Local(local.Address, seen[0].Address)
            ? NatBehaviour.Open
            : NatBehaviour.EndpointIndependent;
    }

    private static bool Local(IPAddress bound, IPAddress seen)
        => !bound.Equals(IPAddress.Any) && bound.Equals(seen);

    private static async Task<IPEndPoint?> Ask(UdpClient socket, string server, TimeSpan timeout)
    {
        try
        {
            var split = server.LastIndexOf(':');

            if (split < 0) return null;

            var host = server.Substring(0, split);

            if (!int.TryParse(server.Substring(split + 1), out var port)) return null;

            var addresses = await Dns.GetHostAddressesAsync(host);
            var target = Array.Find(addresses, a => a.AddressFamily == AddressFamily.InterNetwork);

            if (target == null) return null;

            var transaction = new byte[12];

            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(transaction);

            var request = Request(transaction);

            await socket.SendAsync(request, request.Length, new IPEndPoint(target, port));

            var until = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < until)
            {
                var receive = socket.ReceiveAsync();

                if (await Task.WhenAny(receive, Task.Delay(until - DateTime.UtcNow)) != receive) return null;

                var mapped = Read(receive.Result.Buffer, transaction);

                if (mapped != null) return mapped;
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"{server} did not answer: {ex.Message}");
        }

        return null;
    }

    private static byte[] Request(byte[] transaction)
    {
        var message = new byte[20];

        message[0] = BindingRequest >> 8;
        message[1] = BindingRequest & 0xFF;

        message[4] = (byte)((Magic >> 24) & 0xFF);
        message[5] = (byte)((Magic >> 16) & 0xFF);
        message[6] = (byte)((Magic >> 8) & 0xFF);
        message[7] = (byte)(Magic & 0xFF);

        transaction.CopyTo(message, 8);

        return message;
    }

    private static IPEndPoint? Read(byte[] message, byte[] transaction)
    {
        if (message.Length < 20) return null;

        var type = (ushort)((message[0] << 8) | message[1]);

        if (type != BindingSuccess) return null;

        for (var i = 0; i < 12; i++)
        {
            if (message[8 + i] != transaction[i]) return null;
        }

        var length = (message[2] << 8) | message[3];
        var at = 20;
        var end = Math.Min(message.Length, 20 + length);

        while (at + 4 <= end)
        {
            var attribute = (ushort)((message[at] << 8) | message[at + 1]);
            var size = (message[at + 2] << 8) | message[at + 3];
            var value = at + 4;

            if (value + size > message.Length) return null;

            if (attribute is MappedAddress or XorMappedAddress && size >= 8 && message[value + 1] == 1)
            {
                var port = (message[value + 2] << 8) | message[value + 3];
                var address = new byte[4];

                Array.Copy(message, value + 4, address, 0, 4);

                if (attribute == XorMappedAddress)
                {
                    port ^= (int)(Magic >> 16);

                    for (var i = 0; i < 4; i++)
                        address[i] ^= (byte)((Magic >> (24 - (i * 8))) & 0xFF);
                }

                return new IPEndPoint(new IPAddress(address), port);
            }

            at = value + ((size + 3) & ~3);
        }

        return null;
    }
}