using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace Minnex.Node.Host.Crypto;

/// <summary>
/// Pure-managed FIPS 202 Keccak-f[1600] sponge supporting SHA3-256, SHA3-512, SHAKE128, and SHAKE256.
/// Required because .NET 10 does not expose native SHA-3/SHAKE on macOS (SHA3_256.IsSupported == false).
/// </summary>
internal static class KeccakManaged
{
    static readonly ulong[] RoundConstants =
    [
        0x0000000000000001UL, 0x0000000000008082UL, 0x800000000000808aUL, 0x8000000080008000UL,
        0x000000000000808bUL, 0x0000000080000001UL, 0x8000000080008081UL, 0x8000000000008009UL,
        0x000000000000008aUL, 0x0000000000000088UL, 0x0000000080008009UL, 0x000000008000000aUL,
        0x000000008000808bUL, 0x800000000000008bUL, 0x8000000000008089UL, 0x8000000000008003UL,
        0x8000000000008002UL, 0x8000000000000080UL, 0x000000000000800aUL, 0x800000008000000aUL,
        0x8000000080008081UL, 0x8000000000008080UL, 0x0000000080000001UL, 0x8000000080008008UL,
    ];

    static readonly int[] RhoOffsets =
    [
         0,  1, 62, 28, 27,
        36, 44,  6, 55, 20,
         3, 10, 43, 25, 39,
        41, 45, 15, 21,  8,
        18,  2, 61, 56, 14,
    ];

    static readonly int[] PiLanes =
    [
         0, 10, 20,  5, 15,
        16,  1, 11, 21,  6,
         7, 17,  2, 12, 22,
        23,  8, 18,  3, 13,
        14, 24,  9, 19,  4,
    ];

    public static byte[] Sha3_256(ReadOnlySpan<byte> data)
    {
        var output = new byte[32];
        Sha3_256(data, output);
        return output;
    }

    public static void Sha3_256(ReadOnlySpan<byte> data, Span<byte> output)
    {
        if (output.Length != 32) throw new ArgumentException("SHA3-256 requires a 32-byte output buffer.", nameof(output));
        var sponge = new KeccakSponge(rateBytes: 136, domainByte: 0x06);
        try
        {
            sponge.Absorb(data);
            sponge.FinalizeAbsorb();
            sponge.Squeeze(output);
        }
        finally
        {
            sponge.Zero();
        }
    }

    public static byte[] Sha3_512(ReadOnlySpan<byte> data)
    {
        var output = new byte[64];
        Sha3_512(data, output);
        return output;
    }

    public static void Sha3_512(ReadOnlySpan<byte> data, Span<byte> output)
    {
        if (output.Length != 64) throw new ArgumentException("SHA3-512 requires a 64-byte output buffer.", nameof(output));
        var sponge = new KeccakSponge(rateBytes: 72, domainByte: 0x06);
        try
        {
            sponge.Absorb(data);
            sponge.FinalizeAbsorb();
            sponge.Squeeze(output);
        }
        finally
        {
            sponge.Zero();
        }
    }

    public static void Sha3_512(ReadOnlySpan<byte> part1, ReadOnlySpan<byte> part2, Span<byte> output)
    {
        if (output.Length != 64) throw new ArgumentException("SHA3-512 requires a 64-byte output buffer.", nameof(output));
        var sponge = new KeccakSponge(rateBytes: 72, domainByte: 0x06);
        try
        {
            sponge.Absorb(part1);
            sponge.Absorb(part2);
            sponge.FinalizeAbsorb();
            sponge.Squeeze(output);
        }
        finally
        {
            sponge.Zero();
        }
    }

    public static byte[] Shake128(ReadOnlySpan<byte> data, int outputLength)
    {
        var output = new byte[outputLength];
        Shake128(data, output);
        return output;
    }

    public static void Shake128(ReadOnlySpan<byte> data, Span<byte> output)
    {
        var sponge = new KeccakSponge(rateBytes: 168, domainByte: 0x1F);
        try
        {
            sponge.Absorb(data);
            sponge.FinalizeAbsorb();
            sponge.Squeeze(output);
        }
        finally
        {
            sponge.Zero();
        }
    }

    public static byte[] Shake256(ReadOnlySpan<byte> data, int outputLength)
    {
        var output = new byte[outputLength];
        Shake256(data, output);
        return output;
    }

    public static void Shake256(ReadOnlySpan<byte> data, Span<byte> output)
    {
        var sponge = new KeccakSponge(rateBytes: 136, domainByte: 0x1F);
        try
        {
            sponge.Absorb(data);
            sponge.FinalizeAbsorb();
            sponge.Squeeze(output);
        }
        finally
        {
            sponge.Zero();
        }
    }

    public static void Shake256(ReadOnlySpan<byte> part1, ReadOnlySpan<byte> part2, Span<byte> output)
    {
        var sponge = new KeccakSponge(rateBytes: 136, domainByte: 0x1F);
        try
        {
            sponge.Absorb(part1);
            sponge.Absorb(part2);
            sponge.FinalizeAbsorb();
            sponge.Squeeze(output);
        }
        finally
        {
            sponge.Zero();
        }
    }

    public static KeccakSponge CreateShake128() => new(rateBytes: 168, domainByte: 0x1F);
    public static KeccakSponge CreateShake256() => new(rateBytes: 136, domainByte: 0x1F);

    internal sealed class KeccakSponge
    {
        readonly ulong[] _state = new ulong[25];
        readonly byte[] _block;
        readonly int _rateBytes;
        readonly byte _domainByte;
        int _pos;
        bool _squeezing;

        public KeccakSponge(int rateBytes, byte domainByte)
        {
            _rateBytes = rateBytes;
            _domainByte = domainByte;
            _block = new byte[rateBytes];
        }

        public void Absorb(ReadOnlySpan<byte> input)
        {
            if (_squeezing) throw new InvalidOperationException("Cannot absorb after FinalizeAbsorb.");
            var offset = 0;
            while (offset < input.Length)
            {
                var take = Math.Min(_rateBytes - _pos, input.Length - offset);
                input.Slice(offset, take).CopyTo(_block.AsSpan(_pos, take));
                _pos += take;
                offset += take;
                if (_pos == _rateBytes)
                {
                    XorBlockAndPermute();
                    _pos = 0;
                }
            }
        }

        public void AbsorbByte(byte value)
        {
            ReadOnlySpan<byte> single = [value];
            Absorb(single);
        }

        public void FinalizeAbsorb()
        {
            if (_squeezing) return;
            _block.AsSpan(_pos, _rateBytes - _pos).Clear();
            _block[_pos] ^= _domainByte;
            _block[_rateBytes - 1] ^= 0x80;
            XorBlockAndPermute();
            ExtractBlock();
            _pos = 0;
            _squeezing = true;
        }

        public void Squeeze(Span<byte> output)
        {
            if (!_squeezing) FinalizeAbsorb();
            var offset = 0;
            while (offset < output.Length)
            {
                if (_pos == _rateBytes)
                {
                    Permute(_state);
                    ExtractBlock();
                    _pos = 0;
                }
                var take = Math.Min(_rateBytes - _pos, output.Length - offset);
                _block.AsSpan(_pos, take).CopyTo(output.Slice(offset, take));
                _pos += take;
                offset += take;
            }
        }

        public byte SqueezeByte()
        {
            if (!_squeezing) FinalizeAbsorb();
            if (_pos == _rateBytes)
            {
                Permute(_state);
                ExtractBlock();
                _pos = 0;
            }
            return _block[_pos++];
        }

        public void Zero()
        {
            Array.Clear(_state);
            CryptographicOperations.ZeroMemory(_block);
            _pos = 0;
        }

        void XorBlockAndPermute()
        {
            var lanes = _rateBytes >> 3;
            for (var i = 0; i < lanes; i++)
                _state[i] ^= BinaryPrimitives.ReadUInt64LittleEndian(_block.AsSpan(i << 3, 8));
            Permute(_state);
        }

        void ExtractBlock()
        {
            var lanes = _rateBytes >> 3;
            for (var i = 0; i < lanes; i++)
                BinaryPrimitives.WriteUInt64LittleEndian(_block.AsSpan(i << 3, 8), _state[i]);
        }
    }

    static void Permute(ulong[] state)
    {
        Span<ulong> c = stackalloc ulong[5];
        Span<ulong> d = stackalloc ulong[5];
        Span<ulong> b = stackalloc ulong[25];

        for (var round = 0; round < 24; round++)
        {
            // Theta
            for (var x = 0; x < 5; x++)
                c[x] = state[x] ^ state[x + 5] ^ state[x + 10] ^ state[x + 15] ^ state[x + 20];
            for (var x = 0; x < 5; x++)
                d[x] = c[(x + 4) % 5] ^ BitOperations.RotateLeft(c[(x + 1) % 5], 1);
            for (var i = 0; i < 25; i++)
                state[i] ^= d[i % 5];

            // Rho and Pi
            for (var i = 0; i < 25; i++)
                b[PiLanes[i]] = BitOperations.RotateLeft(state[i], RhoOffsets[i]);

            // Chi
            for (var y = 0; y < 25; y += 5)
            {
                var b0 = b[y];
                var b1 = b[y + 1];
                var b2 = b[y + 2];
                var b3 = b[y + 3];
                var b4 = b[y + 4];
                state[y] = b0 ^ (~b1 & b2);
                state[y + 1] = b1 ^ (~b2 & b3);
                state[y + 2] = b2 ^ (~b3 & b4);
                state[y + 3] = b3 ^ (~b4 & b0);
                state[y + 4] = b4 ^ (~b0 & b1);
            }

            // Iota
            state[0] ^= RoundConstants[round];
        }
    }
}
