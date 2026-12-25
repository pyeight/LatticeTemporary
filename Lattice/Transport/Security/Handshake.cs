using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Lattice.Configuration;
using Lattice.Logging;

namespace Lattice.Transport.Security;

internal sealed class Handshake : IDisposable
{
    private sealed class Pending
    {
        public string Name = string.Empty;
        public byte SenderId;
        public DateTime StartedAt;
    }

    private const int MaxSenderId = byte.MaxValue;

    private readonly SessionSecurity security;
    private readonly NetworkConfiguration config;

    private readonly ConcurrentDictionary<IPEndPoint, Pending> pendingJoins = new();

    private readonly ConcurrentQueue<byte> freeSenderIds = new();

    private X25519KeyPair? clientKeyPair;
    private int nextSenderId = SessionSecurity.HostSenderId;

    internal Handshake(SessionSecurity security, NetworkConfiguration config)
    {
        this.security = security;
        this.config   = config;
    }

    internal byte[] BeginClientExchange()
    {
        clientKeyPair?.Dispose();
        clientKeyPair = SessionSecurity.CreateKeyPair();

        return SessionSecurity.ExportPublicKey(clientKeyPair);
    }

    internal bool CompleteClientExchange(byte[] hostPublicKey, byte[] wrappedSession)
    {
        if (clientKeyPair == null)
        {
            Log.Warn("A key exchange arrived without one having been started.");
            return false;
        }

        var pairwise = SessionSecurity.DerivePairwiseKey(clientKeyPair, hostPublicKey, config.BindingSecret);

        if (pairwise == null) return false;

        try
        {
            return security.UnwrapSession(pairwise, wrappedSession);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pairwise);

            clientKeyPair.Dispose();
            clientKeyPair = null;
        }
    }

    internal void EndClientExchange()
    {
        clientKeyPair?.Dispose();
        clientKeyPair = null;
    }

    internal (byte[] PublicKey, byte[] Wrapped)? OfferSession(IPEndPoint endPoint, string name, byte[] clientPublicKey)
    {
        ExpireStaleJoins();

        if (!pendingJoins.ContainsKey(endPoint) && pendingJoins.Count >= config.MaxConnections * 2)
        {
            Log.Warn($"Refusing a key exchange from {endPoint}: too many joins are already half finished.");
            return null;
        }

        using var hostKeyPair = SessionSecurity.CreateKeyPair();

        var pairwise = SessionSecurity.DerivePairwiseKey(hostKeyPair, clientPublicKey, config.BindingSecret);

        if (pairwise == null) return null;

        try
        {
            if (!TryTakeSenderId(out var senderId))
            {
                Log.Warn($"Refusing a key exchange from {endPoint}: no encryption ids are free.");
                return null;
            }

            security.RememberPeer(endPoint, senderId);

            pendingJoins[endPoint] = new Pending
            {
                Name      = name,
                SenderId  = senderId,
                StartedAt = DateTime.UtcNow
            };

            return (SessionSecurity.ExportPublicKey(hostKeyPair), security.WrapSession(pairwise, senderId));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pairwise);
        }
    }

    internal bool TryFinish(IPEndPoint endPoint, out string name)
    {
        name = string.Empty;

        if (!pendingJoins.TryRemove(endPoint, out var pending)) return false;

        name = pending.Name;

        return true;
    }

    internal void Forget(IPEndPoint endPoint)
    {
        pendingJoins.TryRemove(endPoint, out _);

        if (security.TryGetSenderId(endPoint, out var senderId))
            ReleaseSenderId(senderId);

        security.ForgetPeer(endPoint);
    }

    internal void Reset()
    {
        pendingJoins.Clear();

        while (freeSenderIds.TryDequeue(out _)) { }

        nextSenderId = SessionSecurity.HostSenderId;
    }

    public void Dispose()
    {
        EndClientExchange();
        Reset();
    }

    private void ExpireStaleJoins()
    {
        var now = DateTime.UtcNow;

        foreach (var pair in pendingJoins)
        {
            if (now - pair.Value.StartedAt <= config.ConnectTimeout) continue;

            if (pendingJoins.TryRemove(pair.Key, out var stale))
            {
                ReleaseSenderId(stale.SenderId);
                security.ForgetPeer(pair.Key);

                Log.Debug($"Dropped a half finished join from {pair.Key}.");
            }
        }
    }

    private bool TryTakeSenderId(out byte senderId)
    {
        if (freeSenderIds.TryDequeue(out senderId)) return true;

        var id = Interlocked.Increment(ref nextSenderId);

        if (id > MaxSenderId)
        {
            Interlocked.Exchange(ref nextSenderId, MaxSenderId);
            senderId = 0;

            return false;
        }

        senderId = (byte)id;

        return true;
    }

    private void ReleaseSenderId(byte senderId)
    {
        if (senderId != SessionSecurity.HostSenderId)
            freeSenderIds.Enqueue(senderId);
    }
}