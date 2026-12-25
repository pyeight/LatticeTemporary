using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Lattice.Transport.Security;

internal sealed class PacketCipher : IDisposable
{
    internal const int KeyBytes   = 32;
    internal const int NonceBytes = 12;
    internal const int TagBytes   = 16;

    private const int BlockBytes = 64;

    private const uint Sigma0 = 0x61707865;
    private const uint Sigma1 = 0x3320646e;
    private const uint Sigma2 = 0x79622d32;
    private const uint Sigma3 = 0x6b206574;

    private const uint Mask = 0x3ffffff;

    private readonly uint[] key = new uint[8];

    internal PacketCipher(byte[] keyBytes)
    {
        if (keyBytes == null) throw new ArgumentNullException(nameof(keyBytes));

        if (keyBytes.Length != KeyBytes)
            throw new ArgumentException($"A key has to be {KeyBytes} bytes, not {keyBytes.Length}.", nameof(keyBytes));

        for (var i = 0; i < 8; i++)
            key[i] = BinaryPrimitives.ReadUInt32LittleEndian(keyBytes.AsSpan(i * 4, 4));
    }

    internal void Encrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plaintext, Span<byte> ciphertext, Span<byte> tag,
        ReadOnlySpan<byte> associatedData = default)
    {
        Check(nonce, tag);

        if (ciphertext.Length != plaintext.Length)
            throw new ArgumentException("The ciphertext has to be the same length as the plaintext.", nameof(ciphertext));

        Stream(nonce, 1, plaintext, ciphertext);

        Authenticate(nonce, associatedData, ciphertext, tag);
    }

    internal void Decrypt(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> tag, Span<byte> plaintext,
        ReadOnlySpan<byte> associatedData = default)
    {
        Check(nonce, tag);

        if (plaintext.Length != ciphertext.Length)
            throw new ArgumentException("The plaintext has to be the same length as the ciphertext.", nameof(plaintext));

        Span<byte> expected = stackalloc byte[TagBytes];

        Authenticate(nonce, associatedData, ciphertext, expected);

        if (!CryptographicOperations.FixedTimeEquals(expected, tag))
            throw new CryptographicException("The tag did not match, so the packet was not opened.");

        Stream(nonce, 1, ciphertext, plaintext);
    }

    public void Dispose() => Array.Clear(key, 0, key.Length);

    private static void Check(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> tag)
    {
        if (nonce.Length != NonceBytes)
            throw new ArgumentException($"A nonce has to be {NonceBytes} bytes, not {nonce.Length}.", nameof(nonce));

        if (tag.Length != TagBytes)
            throw new ArgumentException($"A tag has to be {TagBytes} bytes, not {tag.Length}.", nameof(tag));
    }

    private void Authenticate(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> associatedData, ReadOnlySpan<byte> ciphertext,
        Span<byte> tag)
    {
        var length = Padded(associatedData.Length) + Padded(ciphertext.Length) + 16;
        var rented = ArrayPool<byte>.Shared.Rent(length);

        Span<byte> oneTimeKey = stackalloc byte[32];

        try
        {
            var data = rented.AsSpan(0, length);

            data.Clear();

            associatedData.CopyTo(data);
            ciphertext.CopyTo(data[Padded(associatedData.Length)..]);

            BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(length - 16, 8), (ulong)associatedData.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(length - 8, 8), (ulong)ciphertext.Length);

            BlockBytesFor(nonce, 0, oneTimeKey);

            Mac(oneTimeKey, data, tag);

            CryptographicOperations.ZeroMemory(data);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(oneTimeKey);

            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static int Padded(int length) => (length + 15) / 16 * 16;

    private void BlockBytesFor(ReadOnlySpan<byte> nonce, uint counter, Span<byte> destination)
    {
        Span<uint> block = stackalloc uint[16];

        Block(nonce, counter, block);

        for (var i = 0; i < destination.Length; i += 4)
            BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(i, 4), block[i / 4]);
    }

    private void Stream(ReadOnlySpan<byte> nonce, uint counter, ReadOnlySpan<byte> input, Span<byte> output)
    {
        Span<uint> block = stackalloc uint[16];
        Span<byte> keyStream = stackalloc byte[BlockBytes];

        for (var offset = 0; offset < input.Length; offset += BlockBytes)
        {
            Block(nonce, counter, block);

            for (var i = 0; i < 16; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(keyStream.Slice(i * 4, 4), block[i]);

            var taken = Math.Min(BlockBytes, input.Length - offset);

            for (var i = 0; i < taken; i++)
                output[offset + i] = (byte)(input[offset + i] ^ keyStream[i]);

            counter++;
        }
    }

    private void Block(ReadOnlySpan<byte> nonce, uint counter, Span<uint> output)
    {
        Span<uint> start = stackalloc uint[16];

        start[0] = Sigma0;
        start[1] = Sigma1;
        start[2] = Sigma2;
        start[3] = Sigma3;

        for (var i = 0; i < 8; i++)
            start[4 + i] = key[i];

        start[12] = counter;
        start[13] = BinaryPrimitives.ReadUInt32LittleEndian(nonce[..4]);
        start[14] = BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(4, 4));
        start[15] = BinaryPrimitives.ReadUInt32LittleEndian(nonce.Slice(8, 4));

        start.CopyTo(output);

        for (var round = 0; round < 10; round++)
        {
            QuarterRound(output, 0, 4, 8, 12);
            QuarterRound(output, 1, 5, 9, 13);
            QuarterRound(output, 2, 6, 10, 14);
            QuarterRound(output, 3, 7, 11, 15);

            QuarterRound(output, 0, 5, 10, 15);
            QuarterRound(output, 1, 6, 11, 12);
            QuarterRound(output, 2, 7, 8, 13);
            QuarterRound(output, 3, 4, 9, 14);
        }

        for (var i = 0; i < 16; i++)
            output[i] += start[i];
    }

    private static void QuarterRound(Span<uint> state, int a, int b, int c, int d)
    {
        state[a] += state[b]; state[d] = RotateLeft(state[d] ^ state[a], 16);
        state[c] += state[d]; state[b] = RotateLeft(state[b] ^ state[c], 12);
        state[a] += state[b]; state[d] = RotateLeft(state[d] ^ state[a], 8);
        state[c] += state[d]; state[b] = RotateLeft(state[b] ^ state[c], 7);
    }

    private static uint RotateLeft(uint value, int bits) => (value << bits) | (value >> (32 - bits));

    private static void Mac(ReadOnlySpan<byte> macKey, ReadOnlySpan<byte> data, Span<byte> tag)
    {
        var t0 = BinaryPrimitives.ReadUInt32LittleEndian(macKey[..4]);
        var t1 = BinaryPrimitives.ReadUInt32LittleEndian(macKey.Slice(4, 4));
        var t2 = BinaryPrimitives.ReadUInt32LittleEndian(macKey.Slice(8, 4));
        var t3 = BinaryPrimitives.ReadUInt32LittleEndian(macKey.Slice(12, 4));

        var r0 = t0 & 0x3ffffff;
        var r1 = ((t0 >> 26) | (t1 << 6)) & 0x3ffff03;
        var r2 = ((t1 >> 20) | (t2 << 12)) & 0x3ffc0ff;
        var r3 = ((t2 >> 14) | (t3 << 18)) & 0x3f03fff;
        var r4 = (t3 >> 8) & 0x00fffff;

        var s1 = r1 * 5;
        var s2 = r2 * 5;
        var s3 = r3 * 5;
        var s4 = r4 * 5;

        uint h0 = 0, h1 = 0, h2 = 0, h3 = 0, h4 = 0;

        Span<byte> final = stackalloc byte[16];

        for (var offset = 0; offset < data.Length; offset += 16)
        {
            var left = data.Length - offset;

            uint b0, b1, b2, b3, high;

            if (left >= 16)
            {
                var block = data.Slice(offset, 16);

                b0 = BinaryPrimitives.ReadUInt32LittleEndian(block[..4]);
                b1 = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(4, 4));
                b2 = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(8, 4));
                b3 = BinaryPrimitives.ReadUInt32LittleEndian(block.Slice(12, 4));

                high = 1;
            }
            else
            {
                final.Clear();
                data[offset..].CopyTo(final);
                final[left] = 1;

                b0 = BinaryPrimitives.ReadUInt32LittleEndian(final[..4]);
                b1 = BinaryPrimitives.ReadUInt32LittleEndian(final.Slice(4, 4));
                b2 = BinaryPrimitives.ReadUInt32LittleEndian(final.Slice(8, 4));
                b3 = BinaryPrimitives.ReadUInt32LittleEndian(final.Slice(12, 4));

                high = 0;
            }

            h0 += b0 & Mask;
            h1 += ((b0 >> 26) | (b1 << 6)) & Mask;
            h2 += ((b1 >> 20) | (b2 << 12)) & Mask;
            h3 += ((b2 >> 14) | (b3 << 18)) & Mask;
            h4 += (b3 >> 8) | (high << 24);

            var d0 = (ulong)h0 * r0 + (ulong)h1 * s4 + (ulong)h2 * s3 + (ulong)h3 * s2 + (ulong)h4 * s1;
            var d1 = (ulong)h0 * r1 + (ulong)h1 * r0 + (ulong)h2 * s4 + (ulong)h3 * s3 + (ulong)h4 * s2;
            var d2 = (ulong)h0 * r2 + (ulong)h1 * r1 + (ulong)h2 * r0 + (ulong)h3 * s4 + (ulong)h4 * s3;
            var d3 = (ulong)h0 * r3 + (ulong)h1 * r2 + (ulong)h2 * r1 + (ulong)h3 * r0 + (ulong)h4 * s4;
            var d4 = (ulong)h0 * r4 + (ulong)h1 * r3 + (ulong)h2 * r2 + (ulong)h3 * r1 + (ulong)h4 * r0;

            var carry = d0 >> 26; h0 = (uint)d0 & Mask;
            d1 += carry; carry = d1 >> 26; h1 = (uint)d1 & Mask;
            d2 += carry; carry = d2 >> 26; h2 = (uint)d2 & Mask;
            d3 += carry; carry = d3 >> 26; h3 = (uint)d3 & Mask;
            d4 += carry; carry = d4 >> 26; h4 = (uint)d4 & Mask;

            h0 += (uint)carry * 5;
            h1 += h0 >> 26;
            h0 &= Mask;
        }

        h2 += h1 >> 26; h1 &= Mask;
        h3 += h2 >> 26; h2 &= Mask;
        h4 += h3 >> 26; h3 &= Mask;
        h0 += (h4 >> 26) * 5; h4 &= Mask;
        h1 += h0 >> 26; h0 &= Mask;

        var g0 = h0 + 5; var g = g0 >> 26; g0 &= Mask;
        var g1 = h1 + g; g = g1 >> 26; g1 &= Mask;
        var g2 = h2 + g; g = g2 >> 26; g2 &= Mask;
        var g3 = h3 + g; g = g3 >> 26; g3 &= Mask;
        var g4 = h4 + g - (1u << 26);

        var keep = (g4 >> 31) - 1;
        var drop = ~keep;

        h0 = (h0 & drop) | (g0 & keep);
        h1 = (h1 & drop) | (g1 & keep);
        h2 = (h2 & drop) | (g2 & keep);
        h3 = (h3 & drop) | (g3 & keep);
        h4 = (h4 & drop) | (g4 & keep);

        var f0 = (ulong)(h0 | (h1 << 26)) + BinaryPrimitives.ReadUInt32LittleEndian(macKey.Slice(16, 4));
        var f1 = (ulong)((h1 >> 6) | (h2 << 20)) + BinaryPrimitives.ReadUInt32LittleEndian(macKey.Slice(20, 4));
        var f2 = (ulong)((h2 >> 12) | (h3 << 14)) + BinaryPrimitives.ReadUInt32LittleEndian(macKey.Slice(24, 4));
        var f3 = (ulong)((h3 >> 18) | (h4 << 8)) + BinaryPrimitives.ReadUInt32LittleEndian(macKey.Slice(28, 4));

        f1 += f0 >> 32;
        f2 += f1 >> 32;
        f3 += f2 >> 32;

        BinaryPrimitives.WriteUInt32LittleEndian(tag[..4], (uint)f0);
        BinaryPrimitives.WriteUInt32LittleEndian(tag.Slice(4, 4), (uint)f1);
        BinaryPrimitives.WriteUInt32LittleEndian(tag.Slice(8, 4), (uint)f2);
        BinaryPrimitives.WriteUInt32LittleEndian(tag.Slice(12, 4), (uint)f3);
    }
}