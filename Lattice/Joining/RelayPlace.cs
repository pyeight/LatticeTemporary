namespace Lattice.Joining;

public sealed class RelayPlace
{
    public RelayPlace(string host, int port, byte[] session, byte peer, byte[] ticket, int streamPort = 0)
    {
        Host       = host;
        Port       = port;
        Session    = session;
        Peer       = peer;
        Ticket     = ticket;
        StreamPort = streamPort;
    }

    public string Host { get; }

    public int Port { get; }

    public int StreamPort { get; }

    public byte[] Session { get; }

    public byte Peer { get; }

    public byte[] Ticket { get; }

    public JoinTarget Target => JoinTarget.Relay(Hex(Session));

    public override string ToString() => $"{Host}:{Port} as peer {Peer}";

    internal static RelayPlace? Read(object? node)
    {
        var host = Json.Text(node, "host");
        var session = FromHex(Json.Text(node, "session"));
        var ticket = FromHex(Json.Text(node, "ticket"));
        var port = (int)Json.Number(node, "port");

        if (host.Length == 0 || port <= 0 || session.Length != RelayProtocol.SessionBytes
            || ticket.Length != RelayProtocol.TicketBytes)
        {
            return null;
        }

        return new RelayPlace(host, port, session, (byte)Json.Number(node, "peer"), ticket,
            (int)Json.Number(node, "stream_port"));
    }

    internal static string Hex(byte[] bytes)
    {
        var text = new char[bytes.Length * 2];

        for (var i = 0; i < bytes.Length; i++)
        {
            text[i * 2]       = "0123456789abcdef"[bytes[i] >> 4];
            text[(i * 2) + 1] = "0123456789abcdef"[bytes[i] & 0xF];
        }

        return new string(text);
    }

    private static byte[] FromHex(string text)
    {
        if (text.Length == 0 || text.Length % 2 != 0) return [];

        var bytes = new byte[text.Length / 2];

        for (var i = 0; i < bytes.Length; i++)
        {
            var high = Digit(text[i * 2]);
            var low = Digit(text[(i * 2) + 1]);

            if (high < 0 || low < 0) return [];

            bytes[i] = (byte)((high << 4) | low);
        }

        return bytes;

        static int Digit(char character) => character switch
        {
            >= '0' and <= '9' => character - '0',
            >= 'a' and <= 'f' => character - 'a' + 10,
            >= 'A' and <= 'F' => character - 'A' + 10,
            _                 => -1
        };
    }
}