using Lattice.Dispatch;
using Lattice.Logging;
using Lattice.Transport.Security;

namespace Lattice.Configuration;

public sealed class NetworkConfiguration
{
    public PacketTypeWidth TypeWidth { get; set; } = PacketTypeWidth.Byte;

    public int MaxChunkSize { get; set; } = 1200;

    public string SharedSecret { get; set; } = string.Empty;

    internal string BindingSecret => Encryption == EncryptionMode.Authenticated ? SharedSecret : string.Empty;

    public int MaxPacketSize { get; set; } = 1024 * 1024;

    public int MaxIncompletePackets { get; set; } = 256;

    public EncryptionMode Encryption { get; set; } = EncryptionMode.Opportunistic;

    public bool IsEncrypted => Encryption != EncryptionMode.None;

    public IPacketCompressor? Compressor { get; set; } = new Lz4Compressor();

    public int CompressionThreshold { get; set; } = 128;

    public IDispatcher Dispatcher { get; set; } = new QueuedDispatcher();

    public ILatticeLogger Logger { get; set; } = NullLogger.Instance;

    public TimeSpan ConnectionTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan ReliableRetryTime { get; set; } = TimeSpan.FromSeconds(10);

    public TimeSpan ResendInterval { get; set; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan MinResendInterval { get; set; } = TimeSpan.FromMilliseconds(50);

    public TimeSpan MaxResendInterval { get; set; } = TimeSpan.FromSeconds(3);

    public bool MeasureChunkSize { get; set; } = true;

    public TimeSpan ChunkMeasureInterval { get; set; } = TimeSpan.FromMilliseconds(200);

    public TimeSpan ChunkRemeasureInterval { get; set; } = TimeSpan.FromMinutes(5);

    public bool BundlePackets { get; set; } = true;

    public TimeSpan BundleInterval { get; set; } = TimeSpan.FromMilliseconds(8);

    public int BundleMaxChunk { get; set; } = 600;

    public long PacingBytesPerSecond { get; set; } = 1024 * 1024;

    public int PacingBurstBytes { get; set; } = 32 * 1024;

    public double RelayPacingShare { get; set; } = 0.5;

    public long RelayPacingFallback { get; set; } = 128 * 1024;

    public int MaxConnections { get; set; } = 16;

    public bool AllowLoopback { get; set; }

    public bool EnableIPv6 { get; set; } = true;

    public SessionIdentity Identity { get; set; } = new();

    public int ProtocolVersion { get; set; }

    internal void ValidateNetworkConfig()
    {
        if (MaxChunkSize < 128)
            throw new ArgumentOutOfRangeException(nameof(MaxChunkSize), "A chunk must have room for a header and some payload, do not set this too low.");

        if (MaxConnections < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxConnections), "A server needs room for at least one client.");

        if (IsEncrypted && MaxConnections > 254)
            throw new ArgumentOutOfRangeException(nameof(MaxConnections), "Encrypted sessions hold at most 254 clients.");

        if (!string.IsNullOrEmpty(Identity.Application) && string.IsNullOrEmpty(Identity.Game))
            throw new ArgumentException("A shared platform application needs Identity.Game set.", nameof(Identity));

        if (CompressionThreshold < 0)
            throw new ArgumentOutOfRangeException(nameof(CompressionThreshold), "The compression threshold cannot be negative.");

        if (MinResendInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(MinResendInterval), "A resend timer needs a minimum time span above zero.");

        if (MaxResendInterval < MinResendInterval)
            throw new ArgumentOutOfRangeException(nameof(MaxResendInterval), "A resend timer cannot shorten to be lower than its minimum time span.");

        if (ChunkMeasureInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ChunkMeasureInterval), "Chunk tests need an interval above zero, do not set this too low.");

        if (MaxPacketSize < MaxChunkSize)
            throw new ArgumentOutOfRangeException(nameof(MaxPacketSize), "The maximum packet size cannot be smaller than the maximum chunk size, packets need at least one chunk.");

        if (MaxIncompletePackets < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxIncompletePackets), "Clients need room for at least one half-received (incomplete) packet, do not set this too low.");

        if (PacingBytesPerSecond < 0 || RelayPacingFallback < 0)
            throw new ArgumentOutOfRangeException(nameof(PacingBytesPerSecond), "A pacing rate cannot be negative, zero turns pacing off.");

        if (PacingBurstBytes < 1)
            throw new ArgumentOutOfRangeException(nameof(PacingBurstBytes), "A lane must be able to send something at once.");

        if (RelayPacingShare is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(RelayPacingShare), "The share of a relay's budget is above zero and at most one.");

        if (HeartbeatInterval > ConnectionTimeout)
            throw new ArgumentException("The heartbeat interval must be less than the connection timeout.", nameof(HeartbeatInterval));

        if (IsEncrypted && !SessionSecurity.IsSupported)
        {
            throw new PlatformNotSupportedException(
                $"This runtime cannot seal a {Encryption} session. " +
                "Set Encryption to EncryptionMode.None, or run somewhere that can.");
        }

        if (Encryption == EncryptionMode.Authenticated && string.IsNullOrEmpty(SharedSecret))
            throw new ArgumentException("Authenticated encryption needs a shared secret.", nameof(SharedSecret));

        if (Encryption != EncryptionMode.Authenticated && !string.IsNullOrEmpty(SharedSecret))
            Log.Warn($"A shared secret is set but the mode is {Encryption}, so the key exchange is not bound to it.");
    }
}