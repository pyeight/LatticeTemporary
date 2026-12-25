namespace Lattice.Configuration;

public interface IPacketCompressor
{
    bool TryCompress(ReadOnlySpan<byte> source, Span<byte> destination, out int written);

    bool TryDecompress(ReadOnlySpan<byte> source, Span<byte> destination);
}