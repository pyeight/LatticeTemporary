using System.Net;
using System.Net.Sockets;
using System.Text;
using Lattice.Logging;

namespace Lattice.Joining;

internal sealed class InternetGateway : IPortRouter
{
    private const string Discovery = "239.255.255.250";
    private const int DiscoveryPort = 1900;

    private static readonly string[] WantedServices =
    [
        "urn:schemas-upnp-org:service:WANIPConnection:1",
        "urn:schemas-upnp-org:service:WANPPPConnection:1"
    ];

    private readonly Uri control;
    private readonly string service;

    private InternetGateway(Uri control, string service, IPAddress localAddress)
    {
        this.control = control;
        this.service = service;

        LocalAddress = localAddress;
    }

    internal IPAddress LocalAddress { get; }

    internal static async Task<InternetGateway?> Discover(TimeSpan timeout)
    {
        using var socket = new UdpClient(AddressFamily.InterNetwork);

        socket.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        socket.Client.Bind(new IPEndPoint(IPAddress.Any, 0));

        var target = new IPEndPoint(IPAddress.Parse(Discovery), DiscoveryPort);

        foreach (var wanted in WantedServices)
        {
            var search = Encoding.ASCII.GetBytes(
                "M-SEARCH * HTTP/1.1\r\n" +
                $"HOST: {Discovery}:{DiscoveryPort}\r\n" +
                "MAN: \"ssdp:discover\"\r\n" +
                "MX: 2\r\n" +
                $"ST: {wanted}\r\n\r\n");

            for (var attempt = 0; attempt < 2; attempt++)
                await socket.SendAsync(search, search.Length, target);
        }

        var until = DateTime.UtcNow + timeout;
        var seen = new HashSet<string>();

        while (DateTime.UtcNow < until)
        {
            var receive = socket.ReceiveAsync();

            if (await Task.WhenAny(receive, Task.Delay(until - DateTime.UtcNow)) != receive) break;

            var answer = Encoding.ASCII.GetString(receive.Result.Buffer);
            var location = HeaderOf(answer, "LOCATION");

            if (location == null || !seen.Add(location)) continue;
            if (!Uri.TryCreate(location, UriKind.Absolute, out var description)) continue;

            var gateway = await At(description);

            if (gateway != null) return gateway;
        }

        return null;
    }

    public string Name => "UPnP";

    public async Task<IPAddress?> ExternalAddress()
    {
        var answer = await Call("GetExternalIPAddress", string.Empty);
        var text = ValueOf(answer, "NewExternalIPAddress");

        return IPAddress.TryParse(text, out var address) ? address : null;
    }

    public async Task<bool> Map(int port, TimeSpan lifetime, string description)
    {
        var seconds = (int)lifetime.TotalSeconds;
        var answer = await Call("AddPortMapping", Arguments(port, seconds, description));

        if (Succeeded(answer)) return true;

        if (ErrorOf(answer) != 725) return false;

        Log.Debug("The router only keeps permanent mappings, so this one is released on shutdown instead.");

        return Succeeded(await Call("AddPortMapping", Arguments(port, 0, description)));
    }

    public async Task<bool> Unmap(int port)
    {
        var answer = await Call("DeletePortMapping",
            "<NewRemoteHost></NewRemoteHost>" +
            $"<NewExternalPort>{port}</NewExternalPort>" +
            "<NewProtocol>UDP</NewProtocol>");

        return Succeeded(answer) || ErrorOf(answer) == 714;
    }

    private string Arguments(int port, int seconds, string description) =>
        "<NewRemoteHost></NewRemoteHost>" +
        $"<NewExternalPort>{port}</NewExternalPort>" +
        "<NewProtocol>UDP</NewProtocol>" +
        $"<NewInternalPort>{port}</NewInternalPort>" +
        $"<NewInternalClient>{LocalAddress}</NewInternalClient>" +
        "<NewEnabled>1</NewEnabled>" +
        $"<NewPortMappingDescription>{Escape(description)}</NewPortMappingDescription>" +
        $"<NewLeaseDuration>{seconds}</NewLeaseDuration>";

    private async Task<string> Call(string action, string arguments)
    {
        var body =
            "<?xml version=\"1.0\"?>" +
            "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" " +
            "s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
            "<s:Body>" +
            $"<u:{action} xmlns:u=\"{service}\">{arguments}</u:{action}>" +
            "</s:Body></s:Envelope>";

        var headers =
            $"SOAPACTION: \"{service}#{action}\"\r\n" +
            "CONTENT-TYPE: text/xml; charset=\"utf-8\"\r\n";

        return await Http(control, "POST", headers, body) ?? string.Empty;
    }

    internal static async Task<InternetGateway?> At(Uri description)
    {
        var document = await Http(description, "GET", string.Empty, null);

        if (document == null) return null;

        foreach (var wanted in WantedServices)
        {
            var at = document.IndexOf(wanted, StringComparison.OrdinalIgnoreCase);

            if (at < 0) continue;

            var path = ValueOf(document.Substring(at), "controlURL");

            if (string.IsNullOrEmpty(path)) continue;

            if (!Uri.TryCreate(description, path, out var control)) continue;

            var local = LocalAddressFor(description);

            if (local == null) continue;

            Log.Debug($"Found a router at {control} speaking {wanted}.");

            return new InternetGateway(control, wanted, local);
        }

        return null;
    }

    private static IPAddress? LocalAddressFor(Uri gateway)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);

            socket.Connect(gateway.Host, gateway.Port);

            return (socket.LocalEndPoint as IPEndPoint)?.Address;
        }
        catch (Exception ex)
        {
            Log.Debug($"Could not work out which address the router would reach us on: {ex.Message}");
            return null;
        }
    }

    private static async Task<string?> Http(Uri uri, string method, string headers, string? body)
    {
        try
        {
            using var client = new TcpClient();

            var connect = client.ConnectAsync(uri.Host, uri.Port);

            if (await Task.WhenAny(connect, Task.Delay(TimeSpan.FromSeconds(3))) != connect) return null;

            await connect;

            var payload = body == null ? [] : Encoding.UTF8.GetBytes(body);

            var request = Encoding.ASCII.GetBytes(
                $"{method} {uri.PathAndQuery} HTTP/1.1\r\n" +
                $"HOST: {uri.Host}:{uri.Port}\r\n" +
                headers +
                $"CONTENT-LENGTH: {payload.Length}\r\n" +
                "CONNECTION: close\r\n\r\n");

            var message = new byte[request.Length + payload.Length];

            request.CopyTo(message, 0);
            payload.CopyTo(message, request.Length);

            var stream = client.GetStream();

            await stream.WriteAsync(message, 0, message.Length);

            var answer = new MemoryStream();
            var buffer = new byte[4096];

            while (true)
            {
                var read = stream.ReadAsync(buffer, 0, buffer.Length);

                if (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(3))) != read) break;

                var count = await read;

                if (count <= 0) break;

                answer.Write(buffer, 0, count);
            }

            return Encoding.UTF8.GetString(answer.ToArray());
        }
        catch (Exception ex)
        {
            Log.Debug($"The router did not answer {uri}: {ex.Message}");
            return null;
        }
    }

    private static bool Succeeded(string answer)
        => answer.IndexOf("Response", StringComparison.OrdinalIgnoreCase) >= 0
        && answer.IndexOf("errorCode", StringComparison.OrdinalIgnoreCase) < 0;

    private static int ErrorOf(string answer)
        => int.TryParse(ValueOf(answer, "errorCode"), out var code) ? code : 0;

    private static string ValueOf(string document, string tag)
    {
        var open = document.IndexOf("<" + tag, StringComparison.OrdinalIgnoreCase);

        if (open < 0) return string.Empty;

        var start = document.IndexOf('>', open);

        if (start < 0) return string.Empty;

        var end = document.IndexOf("</", start, StringComparison.Ordinal);

        return end < 0 ? string.Empty : document.Substring(start + 1, end - start - 1).Trim();
    }

    private static string? HeaderOf(string answer, string name)
    {
        foreach (var line in answer.Split('\n'))
        {
            var colon = line.IndexOf(':');

            if (colon < 0) continue;

            if (line.Substring(0, colon).Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                return line.Substring(colon + 1).Trim();
        }

        return null;
    }

    private static string Escape(string text)
        => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
}