using System.Net;

namespace Lattice.Server;

public sealed class ConnectionRequest
{
    public IPEndPoint EndPoint { get; }

    public string Name { get; }

    public byte[] Payload { get; }

    public byte[] ResponsePayload { get; private set; } = [];

    public bool IsDenied { get; private set; }

    public DenyReason Reason { get; private set; }

    public string Message { get; private set; } = string.Empty;

    internal ConnectionRequest(IPEndPoint endPoint, string name, byte[] payload)
    {
        EndPoint = endPoint;
        Name     = name;
        Payload  = payload;
    }

    public void Approve(byte[]? responsePayload = null)
    {
        lock (gate)
        {
            if (resolved) return;

            IsDenied        = false;
            ResponsePayload = responsePayload ?? [];

            Resolve();
        }
    }

    public void Deny(string message = "", DenyReason reason = DenyReason.Rejected)
    {
        lock (gate)
        {
            if (resolved) return;

            IsDenied = true;
            Reason   = reason;
            Message  = message;

            Resolve();
        }
    }

    public void Defer()
    {
        lock (gate)
        {
            IsDeferred = true;
        }
    }

    public bool IsDeferred { get; private set; }

    private readonly object gate = new();
    private bool resolved;
    private Action? decided;

    private void Resolve()
    {
        resolved = true;

        var waiting = decided;

        decided = null;

        waiting?.Invoke();
    }

    internal bool WhenDecided(Action then)
    {
        lock (gate)
        {
            if (resolved) return true;

            decided = then;

            return false;
        }
    }
}