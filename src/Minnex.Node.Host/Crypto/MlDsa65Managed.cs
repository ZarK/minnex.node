using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Minnex.Node.Host.Crypto;

/// <summary>
/// Pure-managed NIST FIPS 204 ML-DSA-65 (pure mode, empty context) signature verifier.
/// Implements FIPS 204 Algorithms 3 &amp; 8 with strict signature decoding, norm bounds,
/// canonical hint encoding checks, and constant-time commitment hash comparison.
/// </summary>
public static class MlDsa65Managed
{
    public const int N = 256;
    public const int Q = 8380417; // 2^23 - 2^13 + 1
    public const int D = 13;
    public const int Tau = 49;
    public const int Lambda = 192;
    public const int CTildeBytes = 48; // lambda / 4
    public const int Gamma1 = 1 << 19; // 524288
    public const int Gamma2 = (Q - 1) / 32; // 261888
    public const int K = 6;
    public const int L = 5;
    public const int Eta = 4;
    public const int Beta = Tau * Eta; // 196
    public const int Omega = 55;

    public const int PublicKeyBytes = 1952;
    public const int SignatureBytes = 3309;

    const int ZetaRoot = 1753;
    const int InvNScale = 8347681; // 256^-1 mod 8380417

    static readonly int[] Zetas = BuildZetas();

    static int[] BuildZetas()
    {
        var table = new int[256];
        for (var i = 0; i < 256; i++)
            table[i] = ModPow(ZetaRoot, BitRev8(i), Q);
        return table;
    }

    static int BitRev8(int x)
    {
        var r = 0;
        for (var i = 0; i < 8; i++)
            r = (r << 1) | ((x >> i) & 1);
        return r;
    }

    static int ModPow(int b, int exp, int mod)
    {
        long res = 1;
        long cur = b % mod;
        var e = exp;
        while (e > 0)
        {
            if ((e & 1) != 0) res = (res * cur) % mod;
            cur = (cur * cur) % mod;
            e >>= 1;
        }
        return (int)res;
    }

    /// <summary>Verifies a pure FIPS 204 ML-DSA-65 signature (empty context) over <paramref name="message"/>.</summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        VerifyWithContext(publicKey, message, signature, ReadOnlySpan<byte>.Empty);

    /// <summary>FIPS 204 Algorithm 3 (ML-DSA.Verify) with explicit context (must be &lt;= 255 bytes).</summary>
    public static bool VerifyWithContext(
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature,
        ReadOnlySpan<byte> context)
    {
        if (publicKey.Length != PublicKeyBytes || signature.Length != SignatureBytes || context.Length > 255)
            return false;

        // 1. Decode public key: rho (32 B) || t1[0..5] (each 320 B of 10-bit coefficients).
        var rho = publicKey[..32];
        var t1 = new int[K][];
        for (var i = 0; i < K; i++)
            t1[i] = UnpackT1(publicKey.Slice(32 + i * 320, 320));

        // 2. Decode signature: c_tilde (48 B) || z[0..4] (each 640 B, 20-bit) || h (61 B).
        var cTilde = signature[..CTildeBytes];
        var z = new int[L][];
        const int zBound = Gamma1 - Beta; // 524092
        for (var i = 0; i < L; i++)
        {
            z[i] = UnpackZ(signature.Slice(CTildeBytes + i * 640, 640));
            // Strict norm check: ||z||_inf < gamma1 - beta.
            for (var j = 0; j < N; j++)
            {
                if (Math.Abs(z[i][j]) >= zBound)
                    return false;
            }
        }
        if (!TryUnpackHints(signature.Slice(CTildeBytes + L * 640, Omega + K), out var hints))
            return false;

        // 3. ExpandA(rho)
        var aHat = ExpandA(rho);

        // 4. tr = H(pk, 64); mu = H(tr || 0x00 || len(ctx) || ctx || message, 64)
        Span<byte> tr = stackalloc byte[64];
        KeccakManaged.Shake256(publicKey, tr);

        Span<byte> mu = stackalloc byte[64];
        var muXof = KeccakManaged.CreateShake256();
        try
        {
            muXof.Absorb(tr);
            muXof.AbsorbByte(0x00); // Pure ML-DSA domain byte
            muXof.AbsorbByte((byte)context.Length);
            if (!context.IsEmpty) muXof.Absorb(context);
            muXof.Absorb(message);
            muXof.FinalizeAbsorb();
            muXof.Squeeze(mu);
        }
        finally
        {
            muXof.Zero();
        }

        // 5. c = SampleInBall(c_tilde)
        var cHat = SampleInBall(cTilde);
        Ntt(cHat);

        // Convert z to NTT domain mod q
        var zHat = new int[L][];
        for (var i = 0; i < L; i++)
        {
            zHat[i] = new int[N];
            for (var j = 0; j < N; j++)
                zHat[i][j] = ModQ(z[i][j]);
            Ntt(zHat[i]);
        }

        // 6. Compute w'_Approx = NTT^-1(A_hat * z_hat - c_hat * NTT(t1 * 2^d))
        var w1Bytes = new byte[K * 128];
        var t1Shifted = new int[N];
        var acc = new int[N];
        for (var i = 0; i < K; i++)
        {
            Array.Clear(acc);
            for (var j = 0; j < L; j++)
                PointwiseMulAccumulate(acc, aHat[i][j], zHat[j]);

            for (var j = 0; j < N; j++)
                t1Shifted[j] = (t1[i][j] << D) % Q;
            Ntt(t1Shifted);

            for (var j = 0; j < N; j++)
            {
                var prod = (int)(((long)cHat[j] * t1Shifted[j]) % Q);
                acc[j] = ModQ(acc[j] - prod);
            }
            InvNtt(acc);

            // 7. w'_1 = UseHint(h, w'_Approx) and pack 4-bit w1 coefficients (m = 16 -> [0..15]).
            var outSlice = w1Bytes.AsSpan(i * 128, 128);
            var hRow = hints[i];
            for (var j = 0; j < 128; j++)
            {
                var w0 = UseHint(hRow[2 * j], acc[2 * j]);
                var w1 = UseHint(hRow[2 * j + 1], acc[2 * j + 1]);
                outSlice[j] = (byte)(w0 | (w1 << 4));
            }
        }

        // 8. c_tilde' = H(mu || w1Encode(w'_1), 48)
        Span<byte> cTildePrime = stackalloc byte[CTildeBytes];
        KeccakManaged.Shake256(mu, w1Bytes, cTildePrime);
        return CryptographicOperations.FixedTimeEquals(cTilde, cTildePrime);
    }

    static int[] UnpackT1(ReadOnlySpan<byte> bytes)
    {
        var poly = new int[N];
        for (var i = 0; i < 64; i++)
        {
            int b0 = bytes[5 * i];
            int b1 = bytes[5 * i + 1];
            int b2 = bytes[5 * i + 2];
            int b3 = bytes[5 * i + 3];
            int b4 = bytes[5 * i + 4];
            poly[4 * i] = b0 | ((b1 & 0x03) << 8);
            poly[4 * i + 1] = (b1 >> 2) | ((b2 & 0x0F) << 6);
            poly[4 * i + 2] = (b2 >> 4) | ((b3 & 0x3F) << 4);
            poly[4 * i + 3] = (b3 >> 6) | (b4 << 2);
        }
        return poly;
    }

    static int[] UnpackZ(ReadOnlySpan<byte> bytes)
    {
        var poly = new int[N];
        for (var i = 0; i < 128; i++)
        {
            int b0 = bytes[5 * i];
            int b1 = bytes[5 * i + 1];
            int b2 = bytes[5 * i + 2];
            int b3 = bytes[5 * i + 3];
            int b4 = bytes[5 * i + 4];
            var u0 = b0 | (b1 << 8) | ((b2 & 0x0F) << 16);
            var u1 = (b2 >> 4) | (b3 << 4) | (b4 << 12);
            poly[2 * i] = Gamma1 - u0;
            poly[2 * i + 1] = Gamma1 - u1;
        }
        return poly;
    }

    static bool TryUnpackHints(ReadOnlySpan<byte> y, out byte[][] hints)
    {
        hints = new byte[K][];
        for (var i = 0; i < K; i++)
            hints[i] = new byte[N];

        var index = 0;
        for (var i = 0; i < K; i++)
        {
            int end = y[Omega + i];
            if (end < index || end > Omega)
                return false;
            var first = index;
            while (index < end)
            {
                if (index > first && y[index - 1] >= y[index])
                    return false;
                hints[i][y[index]] = 1;
                index++;
            }
        }
        for (var j = index; j < Omega; j++)
        {
            if (y[j] != 0)
                return false;
        }
        return true;
    }

    static int[][][] ExpandA(ReadOnlySpan<byte> rho)
    {
        var matrix = new int[K][][];
        for (var r = 0; r < K; r++)
        {
            matrix[r] = new int[L][];
            for (var s = 0; s < L; s++)
                matrix[r][s] = RejNttPoly(rho, (byte)s, (byte)r);
        }
        return matrix;
    }

    static int[] RejNttPoly(ReadOnlySpan<byte> rho, byte col, byte row)
    {
        var poly = new int[N];
        var xof = KeccakManaged.CreateShake128();
        Span<byte> buf = stackalloc byte[3];
        try
        {
            xof.Absorb(rho);
            xof.AbsorbByte(col);
            xof.AbsorbByte(row);
            xof.FinalizeAbsorb();
            var idx = 0;
            while (idx < N)
            {
                xof.Squeeze(buf);
                var val = buf[0] | (buf[1] << 8) | ((buf[2] & 0x7F) << 16);
                if (val < Q) poly[idx++] = val;
            }
        }
        finally
        {
            xof.Zero();
        }
        return poly;
    }

    static int[] SampleInBall(ReadOnlySpan<byte> cTilde)
    {
        var c = new int[N];
        var xof = KeccakManaged.CreateShake256();
        Span<byte> signBytes = stackalloc byte[8];
        try
        {
            xof.Absorb(cTilde);
            xof.FinalizeAbsorb();
            xof.Squeeze(signBytes);
            var signs = BinaryPrimitives.ReadUInt64LittleEndian(signBytes);

            for (var i = N - Tau; i < N; i++)
            {
                int j;
                do { j = xof.SqueezeByte(); } while (j > i);
                c[i] = c[j];
                c[j] = (signs & 1UL) == 1UL ? Q - 1 : 1;
                signs >>= 1;
            }
        }
        finally
        {
            xof.Zero();
        }
        return c;
    }

    internal static void Ntt(int[] w)
    {
        var m = 0;
        for (var len = 128; len >= 1; len >>= 1)
        {
            for (var start = 0; start < N; start += 2 * len)
            {
                var z = Zetas[++m];
                for (var j = start; j < start + len; j++)
                {
                    var t = (int)(((long)z * w[j + len]) % Q);
                    w[j + len] = ModQ(w[j] - t);
                    w[j] = ModQ(w[j] + t);
                }
            }
        }
    }

    internal static void InvNtt(int[] w)
    {
        var m = 256;
        for (var len = 1; len < N; len <<= 1)
        {
            for (var start = 0; start < N; start += 2 * len)
            {
                var z = Q - Zetas[--m];
                for (var j = start; j < start + len; j++)
                {
                    var t = w[j];
                    w[j] = ModQ(t + w[j + len]);
                    w[j + len] = (int)(((long)z * ModQ(t - w[j + len])) % Q);
                }
            }
        }
        for (var j = 0; j < N; j++)
            w[j] = (int)(((long)w[j] * InvNScale) % Q);
    }

    static void PointwiseMulAccumulate(int[] acc, int[] a, int[] b)
    {
        for (var j = 0; j < N; j++)
        {
            var prod = (int)(((long)a[j] * b[j]) % Q);
            acc[j] = ModQ(acc[j] + prod);
        }
    }

    static int UseHint(byte h, int r)
    {
        var rPlus = ModQ(r);
        const int twoGamma2 = 2 * Gamma2; // 523776
        var r0 = rPlus % twoGamma2;
        if (r0 > Gamma2) r0 -= twoGamma2;
        int r1;
        if (rPlus - r0 == Q - 1)
        {
            r1 = 0;
            r0 -= 1;
        }
        else
        {
            r1 = (rPlus - r0) / twoGamma2;
        }

        if (h == 1)
            return r0 > 0 ? (r1 + 1) & 15 : (r1 + 15) & 15;
        return r1;
    }

    static int ModQ(int x)
    {
        var r = x % Q;
        return r < 0 ? r + Q : r;
    }
}
