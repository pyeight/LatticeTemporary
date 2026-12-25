using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Lattice.Logging;

namespace Lattice.Transport.Security;

internal sealed class SessionSecurity : IDisposable
{
    private const int KeyBytes       = 32;
    private const int PublicKeyBytes = X25519.KeyBytes;
    private const int SaltBytes      = 7;

    internal const int CounterBytes = 4;
    internal const int TagBytes     = 16;

    private const int NonceBytes = SaltBytes + 1 + CounterBytes;

    internal const int Overhead = CounterBytes + TagBytes;

    internal const byte HostSenderId = 0;

    private byte[]? groupKey;
    private byte[]? salt;

    private byte ourSenderId = HostSenderId;
    private long ourCounter;

    private readonly ConcurrentBag<PacketCipher> ciphers = new();

    private readonly ConcurrentDictionary<IPEndPoint, byte> peerSenderIds = new();

    private readonly ConcurrentDictionary<IPEndPoint, ReplayWindow> replayWindows = new();

    private static readonly Lazy<bool> SealingSupported = new(() =>
    {
        try
        {
            using var probe = new PacketCipher(new byte[KeyBytes]);

            Span<byte> nonce = stackalloc byte[PacketCipher.NonceBytes];
            Span<byte> tag = stackalloc byte[PacketCipher.TagBytes];

            probe.Encrypt(nonce, ReadOnlySpan<byte>.Empty, Span<byte>.Empty, tag);

            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"This runtime cannot seal packets: {ex.GetType().Name}.");

            return false;
        }
    });

    internal static bool IsSupported => SealingSupported.Value;

    internal bool Ready => groupKey != null && salt != null;

    internal void StartSession()
    {
        groupKey    = RandomBytes(KeyBytes);
        salt        = RandomBytes(SaltBytes);
        ourSenderId = HostSenderId;
        ourCounter  = 0;

        ClearCiphers();
        peerSenderIds.Clear();
        replayWindows.Clear();

        Log.Info("Packet encryption session started.");
    }

    internal void AdoptSession(byte[] key, byte[] sessionSalt, byte senderId)
    {
        groupKey    = key;
        salt        = sessionSalt;
        ourSenderId = senderId;
        ourCounter  = 0;

        ClearCiphers();
        replayWindows.Clear();

        Log.Info($"Packet encryption established (sender id {senderId}).");
    }

    internal void EndSession()
    {
        if (groupKey != null)
            CryptographicOperations.ZeroMemory(groupKey);

        groupKey   = null;
        salt       = null;
        ourCounter = 0;

        ClearCiphers();
        peerSenderIds.Clear();
        replayWindows.Clear();
    }

    internal void RememberPeer(IPEndPoint endPoint, byte senderId) => peerSenderIds[endPoint] = senderId;

    internal void ForgetPeer(IPEndPoint endPoint)
    {
        peerSenderIds.TryRemove(endPoint, out _);
        replayWindows.TryRemove(endPoint, out _);
    }

    internal bool TryGetSenderId(IPEndPoint endPoint, out byte senderId) => peerSenderIds.TryGetValue(endPoint, out senderId);

    internal static X25519KeyPair CreateKeyPair() => new();

    internal static byte[] ExportPublicKey(X25519KeyPair keyPair) => keyPair.PublicKey;

    internal static byte[]? DerivePairwiseKey(X25519KeyPair ours, byte[] theirPublicKey, string sharedSecret)
    {
        if (theirPublicKey.Length != PublicKeyBytes)
        {
            Log.Warn($"Rejected a public key of {theirPublicKey.Length} bytes.");
            return null;
        }

        var shared = X25519.Agree(ours.PrivateKey, theirPublicKey);

        if (shared == null)
        {
            Log.Warn("Could not agree a key: the public key has no useful order.");
            return null;
        }

        var binding = string.IsNullOrEmpty(sharedSecret) ? Array.Empty<byte>() : Stretch(sharedSecret);
        var material = new byte[binding.Length + shared.Length];

        try
        {
            binding.CopyTo(material, 0);
            shared.CopyTo(material, binding.Length);

            using var sha = SHA256.Create();

            return sha.ComputeHash(material);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    private const int StretchRounds = 200_000;
    private static readonly byte[] StretchSalt = Encoding.UTF8.GetBytes("Lattice shared secret v1");
    private static readonly ConcurrentDictionary<string, byte[]> Stretched = new();

    private static byte[] Stretch(string secret)
    {
        if (Stretched.TryGetValue(secret, out var known)) return known;

        using var derive = new Rfc2898DeriveBytes(secret, StretchSalt, StretchRounds, HashAlgorithmName.SHA256);

        var key = derive.GetBytes(32);

        if (Stretched.Count > 16) Stretched.Clear();

        Stretched[secret] = key;

        return key;
    }

    internal byte[] WrapSession(byte[] pairwiseKey, byte senderId)
    {
        var plain = new byte[KeyBytes + SaltBytes + 1];

        groupKey!.CopyTo(plain, 0);
        salt!.CopyTo(plain, KeyBytes);
        plain[KeyBytes + SaltBytes] = senderId;

        var nonce = RandomBytes(NonceBytes);
        var output = new byte[NonceBytes + plain.Length + TagBytes];

        nonce.CopyTo(output, 0);

        using var aes = new PacketCipher(pairwiseKey);

        aes.Encrypt(nonce,
            plain,
            output.AsSpan(NonceBytes, plain.Length),
            output.AsSpan(NonceBytes + plain.Length, TagBytes));

        CryptographicOperations.ZeroMemory(plain);

        return output;
    }

    internal bool UnwrapSession(byte[] pairwiseKey, byte[] wrapped)
    {
        var plainLength = KeyBytes + SaltBytes + 1;

        if (wrapped.Length != NonceBytes + plainLength + TagBytes)
        {
            Log.Warn("The wrapped session key was the wrong size.");
            return false;
        }

        try
        {
            var plain = new byte[plainLength];

            using var aes = new PacketCipher(pairwiseKey);

            aes.Decrypt(wrapped.AsSpan(0, NonceBytes),
                wrapped.AsSpan(NonceBytes, plainLength),
                wrapped.AsSpan(NonceBytes + plainLength, TagBytes),
                plain);

            AdoptSession(plain[..KeyBytes], plain[KeyBytes..(KeyBytes + SaltBytes)], plain[plainLength - 1]);

            return true;
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not open the session key: {ex.Message}");
            return false;
        }
    }

    internal bool TrySeal(ReadOnlySpan<byte> plain, Span<byte> destination, ReadOnlySpan<byte> header)
    {
        if (!Ready) return false;

        var counter = Interlocked.Increment(ref ourCounter);

        Span<byte> nonce = stackalloc byte[NonceBytes];
        BuildNonce(nonce, ourSenderId, counter);

        destination[0] = (byte)counter;
        destination[1] = (byte)(counter >> 8);
        destination[2] = (byte)(counter >> 16);
        destination[3] = (byte)(counter >> 24);

        var aes = BorrowCipher();

        try
        {
            aes.Encrypt(nonce,
                plain,
                destination.Slice(CounterBytes, plain.Length),
                destination.Slice(CounterBytes + plain.Length, TagBytes),
                header);

            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"Could not seal a packet: {ex.Message}");
            return false;
        }
        finally
        {
            ReturnCipher(aes);
        }
    }

    internal bool TryOpen(IPEndPoint from, ReadOnlySpan<byte> body, Span<byte> destination, ReadOnlySpan<byte> header)
    {
        if (!Ready) return false;

        if (body.Length < Overhead) return false;

        var counter  = (long)body[0] | ((long)body[1] << 8) | ((long)body[2] << 16) | ((long)body[3] << 24);
        var senderId = peerSenderIds.TryGetValue(from, out var id) ? id : HostSenderId;

        Span<byte> nonce = stackalloc byte[NonceBytes];
        BuildNonce(nonce, senderId, counter);

        var cipherLength = body.Length - Overhead;
        var aes = BorrowCipher();

        try
        {
            aes.Decrypt(nonce,
                body.Slice(CounterBytes, cipherLength),
                body.Slice(CounterBytes + cipherLength, TagBytes),
                destination[..cipherLength],
                header);
        }
        catch (Exception ex)
        {
            Log.Trace($"Dropped a packet that would not open: {ex.Message}");
            return false;
        }
        finally
        {
            ReturnCipher(aes);
        }

        if (replayWindows.GetOrAdd(from, _ => new ReplayWindow()).Accept(counter))
            return true;

        Log.Trace($"Dropped a replayed packet from {from} (counter {counter})");

        return false;
    }

    public void Dispose() => EndSession();

    private PacketCipher BorrowCipher() => ciphers.TryTake(out var cipher) ? cipher : new PacketCipher(groupKey!);

    private void ReturnCipher(PacketCipher cipher) => ciphers.Add(cipher);

    private void ClearCiphers()
    {
        while (ciphers.TryTake(out var cipher))
            cipher.Dispose();
    }

    private void BuildNonce(Span<byte> nonce, byte senderId, long counter)
    {
        salt!.CopyTo(nonce);

        nonce[SaltBytes] = senderId;

        nonce[SaltBytes + 1] = (byte)counter;
        nonce[SaltBytes + 2] = (byte)(counter >> 8);
        nonce[SaltBytes + 3] = (byte)(counter >> 16);
        nonce[SaltBytes + 4] = (byte)(counter >> 24);
    }

    private static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];

        using var rng = RandomNumberGenerator.Create();
        rng.GetBytes(bytes);

        return bytes;
    }
}