using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Lattice.Logging;

namespace Lattice.Joining;

internal sealed class NatPmp : IPortRouter
{
    private const int Port = 5351;
    private const byte Version = 0;
    private const byte AskAddress = 0;
    private const byte MapUdp = 1;

    private const byte AnswerFlag = 128;

    private readonly IPAddress gateway;

    private NatPmp(IPAddress gateway) => this.gateway = gateway;

    public string Name => "NAT-PMP";

    internal static async Task<NatPmp?> Discover(TimeSpan timeout)
    {
        foreach (var address in Gateways())
        {
            var router = new NatPmp(address);
            var answer = await router.Exchange([Version, AskAddress], 12, timeout);

            if (answer == null) continue;

            Log.Debug($"Found a gateway at {address} speaking NAT-PMP.");

            return router;
        }

        return null;
    }

    public async Task<IPAddress?> ExternalAddress()
    {
        var answer = await Exchange([Version, AskAddress], 12, TimeSpan.FromSeconds(2));

        if (answer == null) return null;

        return new IPAddress(answer.AsSpan(8, 4).ToArray());
    }

    public async Task<bool> Map(int port, TimeSpan lifetime, string description)
    {
        _ = description;

        var answer = await Exchange(Request(port, (uint)lifetime.TotalSeconds), 16, TimeSpan.FromSeconds(2));

        if (answer == null) return false;

        var result = (answer[2] << 8) | answer[3];

        if (result != 0)
        {
            Log.Debug($"The gateway refused a mapping for port {port}, result {result}.");
            return false;
        }

        var given = (answer[10] << 8) | answer[11];

        if (given == port) return true;

        Log.Debug($"The gateway offered port {given} instead of {port}, which does not help.");

        await Unmap(given);

        return false;
    }

    public async Task<bool> Unmap(int port)
    {
        var answer = await Exchange(Request(port, 0), 16, TimeSpan.FromSeconds(2));

        return answer != null && ((answer[2] << 8) | answer[3]) == 0;
    }

    private static byte[] Request(int port, uint seconds) =>
    [
        Version, MapUdp,
        0, 0,
        (byte)(port >> 8), (byte)port,
        (byte)(port >> 8), (byte)port,
        (byte)(seconds >> 24), (byte)(seconds >> 16), (byte)(seconds >> 8), (byte)seconds
    ];

    private async Task<byte[]?> Exchange(byte[] request, int expected, TimeSpan timeout)
    {
        try
        {
            using var socket = new UdpClient(AddressFamily.InterNetwork);

            socket.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

            await socket.SendAsync(request, request.Length, new IPEndPoint(gateway, Port));

            var until = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < until)
            {
                var receive = socket.ReceiveAsync();

                if (await Task.WhenAny(receive, Task.Delay(until - DateTime.UtcNow)) != receive) return null;

                var answer = receive.Result.Buffer;

                if (answer.Length < expected) continue;
                if (answer[0] != Version || answer[1] != request[1] + AnswerFlag) continue;

                return answer;
            }
        }
        catch (Exception ex)
        {
            Log.Debug($"The gateway at {gateway} did not answer: {ex.Message}");
        }

        return null;
    }

    private static IEnumerable<IPAddress> Gateways()
    {
        var seen = new HashSet<string>();

        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up) continue;
            if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

            foreach (var entry in adapter.GetIPProperties().GatewayAddresses)
            {
                if (entry.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (Equals(entry.Address, IPAddress.Any)) continue;
                if (!seen.Add(entry.Address.ToString())) continue;

                yield return entry.Address;
            }
        }
    }
}