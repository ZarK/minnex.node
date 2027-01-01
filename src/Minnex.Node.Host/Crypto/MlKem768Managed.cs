using System.Security.Cryptography;

namespace Minnex.Node.Host.Crypto;

/// <summary>
/// Pure-managed NIST FIPS 203 ML-KEM-768 implementation (KeyGen, Encaps, Decaps).
/// Enforces FIPS 203 §7.2 encapsulation-key modulus validation (&lt; q = 3329), division-free
/// constant-time compression, constant-time implicit rejection on decapsulation mismatch,
/// and memory zeroization of secret intermediates.
/// </summary>
public static class MlKem768Managed
{
    public const int N = 256;
    public const int Q = 3329;
    public const int K = 3;
    public const int Eta1 = 2;
    public const int Eta2 = 2;
    public const int Du = 10;
    public const int Dv = 4;

    public const int EncapsulationKeyBytes = 1184;
    public const int DecapsulationKeyBytes = 2400;
    public const int SeedBytes = 64;
    public const int CiphertextBytes = 1088;
    public const int SharedSecretBytes = 32;

    const int NttInvScale = 3303; // 128^-1 mod 3329
    // ceil(2^38 / 3329) = 82570715; exact for all ((x << d) + 1664) with x in [0, 3328], d in {1, 4, 10}.
    const ulong CompressBarrettMul = 82570715UL;

    static readonly int[] Zetas = BuildZetas();
    static readonly int[] Gammas = BuildGammas();

    static int[] BuildZetas()
    {
        var table = new int[128];
        for (var i = 0; i < 128; i++)
            table[i] = ModPow(17, BitRev7(i), Q);
        return table;
    }

    static int[] BuildGammas()
    {
        var table = new int[128];
        for (var i = 0; i < 128; i++)
            table[i] = ModPow(17, 2 * BitRev7(i) + 1, Q);
        return table;
    }

    static int BitRev7(int x)
    {
        var r = 0;
        for (var i = 0; i < 7; i++)
            r = (r << 1) | ((x >> i) & 1);
        return r;
    }

    static int ModPow(int b, int exp, int mod)
    {
        var res = 1;
        var cur = b % mod;
        var e = exp;
        while (e > 0)
        {
            if ((e & 1) != 0) res = (res * cur) % mod;
            cur = (cur * cur) % mod;
            e >>= 1;
        }
        return res;
    }

    /// <summary>
    /// Validates a FIPS 203 ML-KEM-768 encapsulation key: exact length (1,184 B) and
    /// every 12-bit coefficient strictly &lt; q = 3329 (FIPS 203 §7.2 modulus check).
    /// </summary>
    public static bool IsValidEncapsulationKey(ReadOnlySpan<byte> ek)
    {
        if (ek.Length != EncapsulationKeyBytes) return false;
        uint invalidMask = 0;
        for (var offset = 0; offset < 384 * K; offset += 3)
        {
            uint b0 = ek[offset];
            uint b1 = ek[offset + 1];
            uint b2 = ek[offset + 2];
            var c0 = b0 | ((b1 & 0x0Fu) << 8);
            var c1 = (b1 >> 4) | (b2 << 4);
            // Underflows (sets MSB) iff c >= 3329.
            invalidMask |= unchecked((3328u - c0) | (3328u - c1));
        }
        return (invalidMask & 0x8000_0000u) == 0;
    }

    /// <summary>Generates a fresh ML-KEM-768 keypair along with its 64-byte FIPS 203 seed (d || z).</summary>
    public static (byte[] EncapsulationKey, byte[] DecapsulationKey, byte[] Seed) KeyGenWithSeed()
    {
        var seed = new byte[SeedBytes];
        RandomNumberGenerator.Fill(seed);
        var (ek, dk) = KeyGenInternal(seed.AsSpan(0, 32), seed.AsSpan(32, 32));
        return (ek, dk, seed);
    }

    /// <summary>Generates a fresh ML-KEM-768 keypair (ek: 1184 B, dk: 2400 B).</summary>
    public static (byte[] EncapsulationKey, byte[] DecapsulationKey) KeyGen()
    {
        Span<byte> seed = stackalloc byte[SeedBytes];
        RandomNumberGenerator.Fill(seed);
        try
        {
            return KeyGenInternal(seed[..32], seed[32..]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <summary>FIPS 203 Algorithm 16 (ML-KEM.KeyGen_internal): deterministic key generation from (d, z).</summary>
    public static (byte[] EncapsulationKey, byte[] DecapsulationKey) KeyGenInternal(ReadOnlySpan<byte> d, ReadOnlySpan<byte> z)
    {
        if (d.Length != 32) throw new ArgumentException("Seed d must be 32 bytes.", nameof(d));
        if (z.Length != 32) throw new ArgumentException("Seed z must be 32 bytes.", nameof(z));

        var (ekPke, dkPke) = KpkeKeyGen(d);
        var dk = new byte[DecapsulationKeyBytes];
        try
        {
            dkPke.CopyTo(dk.AsSpan(0, 1152));
            ekPke.CopyTo(dk.AsSpan(1152, 1184));
            KeccakManaged.Sha3_256(ekPke, dk.AsSpan(2336, 32));
            z.CopyTo(dk.AsSpan(2368, 32));
            return (ekPke, dk);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dkPke);
        }
    }

    /// <summary>FIPS 203 Algorithm 20 (ML-KEM.Encaps): validates ek and returns (ct: 1088 B, ss: 32 B).</summary>
    public static (byte[] Ciphertext, byte[] SharedSecret) Encaps(ReadOnlySpan<byte> ek)
    {
        Span<byte> m = stackalloc byte[32];
        RandomNumberGenerator.Fill(m);
        try
        {
            return EncapsInternal(ek, m);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(m);
        }
    }

    /// <summary>FIPS 203 Algorithm 17 (ML-KEM.Encaps_internal): deterministic encapsulation from (ek, m).</summary>
    public static (byte[] Ciphertext, byte[] SharedSecret) EncapsInternal(ReadOnlySpan<byte> ek, ReadOnlySpan<byte> m)
    {
        if (m.Length != 32) throw new ArgumentException("Randomness m must be 32 bytes.", nameof(m));
        if (!IsValidEncapsulationKey(ek))
            throw new CryptographicException("Invalid ML-KEM-768 encapsulation key (length or modulus check failed).");

        Span<byte> hEk = stackalloc byte[32];
        Span<byte> kr = stackalloc byte[64];
        try
        {
            KeccakManaged.Sha3_256(ek, hEk);
            KeccakManaged.Sha3_512(m, hEk, kr);
            var ct = KpkeEncrypt(ek, m, kr[32..]);
            var ss = kr[..32].ToArray();
            return (ct, ss);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hEk);
            CryptographicOperations.ZeroMemory(kr);
        }
    }

    /// <summary>
    /// FIPS 203 Algorithm 21/18 (ML-KEM.Decaps): constant-time decapsulation with implicit rejection.
    /// </summary>
    public static byte[] Decaps(ReadOnlySpan<byte> dk, ReadOnlySpan<byte> ct)
    {
        if (dk.Length != DecapsulationKeyBytes)
            throw new CryptographicException($"Invalid ML-KEM-768 decapsulation key length (expected {DecapsulationKeyBytes}).");
        if (ct.Length != CiphertextBytes)
            throw new CryptographicException($"Invalid ML-KEM-768 ciphertext length (expected {CiphertextBytes}).");

        var dkPke = dk[..1152];
        var ekPke = dk.Slice(1152, 1184);
        var h = dk.Slice(2336, 32);
        var z = dk.Slice(2368, 32);

        if (!IsValidEncapsulationKey(ekPke))
            throw new CryptographicException("Embedded ML-KEM-768 encapsulation key failed modulus check.");
        Span<byte> expectedH = stackalloc byte[32];
        KeccakManaged.Sha3_256(ekPke, expectedH);
        if (!CryptographicOperations.FixedTimeEquals(expectedH, h))
            throw new CryptographicException("ML-KEM-768 decapsulation key hash check failed.");

        Span<byte> mPrime = stackalloc byte[32];
        Span<byte> krPrime = stackalloc byte[64];
        Span<byte> kBar = stackalloc byte[32];
        byte[]? cPrime = null;
        try
        {
            KpkeDecrypt(dkPke, ct, mPrime);
            KeccakManaged.Sha3_512(mPrime, h, krPrime);
            KeccakManaged.Shake256(z, ct, kBar);
            cPrime = KpkeEncrypt(ekPke, mPrime, krPrime[32..]);

            // Constant-time comparison of ct and cPrime -> mask = 0xFF if different, 0x00 if equal.
            uint diff = 0;
            for (var i = 0; i < CiphertextBytes; i++)
                diff |= (uint)(ct[i] ^ cPrime[i]);
            var rejectMask = (byte)-(int)((diff | unchecked(0u - diff)) >> 31);
            var acceptMask = (byte)~rejectMask;

            var output = new byte[SharedSecretBytes];
            for (var i = 0; i < SharedSecretBytes; i++)
                output[i] = (byte)((krPrime[i] & acceptMask) | (kBar[i] & rejectMask));
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mPrime);
            CryptographicOperations.ZeroMemory(krPrime);
            CryptographicOperations.ZeroMemory(kBar);
            if (cPrime is not null) CryptographicOperations.ZeroMemory(cPrime);
        }
    }

    /// <summary>Decapsulates using a 64-byte FIPS 203 private seed (d || z).</summary>
    public static byte[] DecapsFromSeed(ReadOnlySpan<byte> seed64, ReadOnlySpan<byte> ct)
    {
        if (seed64.Length != SeedBytes)
            throw new CryptographicException($"Invalid ML-KEM-768 seed length (expected {SeedBytes}).");
        var (_, dk) = KeyGenInternal(seed64[..32], seed64[32..]);
        try
        {
            return Decaps(dk, ct);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dk);
        }
    }

    // ---- Internal K-PKE routines (FIPS 203 Algorithms 13, 14, 15) --------------------------------------

    static (byte[] Ek, byte[] Dk) KpkeKeyGen(ReadOnlySpan<byte> d)
    {
        Span<byte> dWithK = stackalloc byte[33];
        d.CopyTo(dWithK);
        dWithK[32] = K;
        Span<byte> rhoSigma = stackalloc byte[64];
        try
        {
            KeccakManaged.Sha3_512(dWithK, rhoSigma);
            var rho = rhoSigma[..32];
            var sigma = rhoSigma[32..];

            var aHat = GenerateMatrixA(rho, transposed: false);
            var sHat = new int[K][];
            var eHat = new int[K][];
            Span<byte> prfOut = stackalloc byte[64 * Eta1];
            byte nonce = 0;
            for (var i = 0; i < K; i++)
            {
                PrfEta2(sigma, nonce++, prfOut);
                sHat[i] = SamplePolyCbd2(prfOut);
                Ntt(sHat[i]);
            }
            for (var i = 0; i < K; i++)
            {
                PrfEta2(sigma, nonce++, prfOut);
                eHat[i] = SamplePolyCbd2(prfOut);
                Ntt(eHat[i]);
            }
            CryptographicOperations.ZeroMemory(prfOut);

            var tHat = new int[K][];
            for (var i = 0; i < K; i++)
            {
                var acc = new int[N];
                for (var j = 0; j < K; j++)
                    MultiplyAccumulateNtt(acc, aHat[i][j], sHat[j]);
                PolyAddInPlace(acc, eHat[i]);
                tHat[i] = acc;
            }

            var ek = new byte[EncapsulationKeyBytes];
            for (var i = 0; i < K; i++)
                ByteEncode12(tHat[i], ek.AsSpan(i * 384, 384));
            rho.CopyTo(ek.AsSpan(384 * K, 32));

            var dk = new byte[384 * K];
            for (var i = 0; i < K; i++)
            {
                ByteEncode12(sHat[i], dk.AsSpan(i * 384, 384));
                Array.Clear(sHat[i]);
                Array.Clear(eHat[i]);
            }
            return (ek, dk);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dWithK);
            CryptographicOperations.ZeroMemory(rhoSigma);
        }
    }

    static byte[] KpkeEncrypt(ReadOnlySpan<byte> ek, ReadOnlySpan<byte> m, ReadOnlySpan<byte> r)
    {
        var tHat = new int[K][];
        for (var i = 0; i < K; i++)
            tHat[i] = ByteDecode12(ek.Slice(i * 384, 384));
        var rho = ek.Slice(384 * K, 32);

        var aHatT = GenerateMatrixA(rho, transposed: true);
        var yHat = new int[K][];
        var e1 = new int[K][];
        Span<byte> prfOut = stackalloc byte[64 * Eta2];
        byte nonce = 0;
        for (var i = 0; i < K; i++)
        {
            PrfEta2(r, nonce++, prfOut);
            yHat[i] = SamplePolyCbd2(prfOut);
            Ntt(yHat[i]);
        }
        for (var i = 0; i < K; i++)
        {
            PrfEta2(r, nonce++, prfOut);
            e1[i] = SamplePolyCbd2(prfOut);
        }
        PrfEta2(r, nonce, prfOut);
        var e2 = SamplePolyCbd2(prfOut);
        CryptographicOperations.ZeroMemory(prfOut);

        var u = new int[K][];
        for (var i = 0; i < K; i++)
        {
            var acc = new int[N];
            for (var j = 0; j < K; j++)
                MultiplyAccumulateNtt(acc, aHatT[i][j], yHat[j]);
            InvNtt(acc);
            PolyAddInPlace(acc, e1[i]);
            u[i] = acc;
        }

        var v = new int[N];
        for (var j = 0; j < K; j++)
            MultiplyAccumulateNtt(v, tHat[j], yHat[j]);
        InvNtt(v);
        PolyAddInPlace(v, e2);

        // Add mu = Decompress_1(ByteDecode_1(m))
        for (var i = 0; i < N; i++)
        {
            var bit = (m[i >> 3] >> (i & 7)) & 1;
            var mu = bit == 1 ? 1665 : 0; // round(3329 / 2) = 1665
            v[i] = ModQ(v[i] + mu);
        }

        var ct = new byte[CiphertextBytes];
        Span<int> compressed = stackalloc int[N];
        for (var i = 0; i < K; i++)
        {
            for (var j = 0; j < N; j++)
                compressed[j] = Compress(u[i][j], Du);
            ByteEncode10(compressed, ct.AsSpan(i * 320, 320));
        }
        for (var j = 0; j < N; j++)
            compressed[j] = Compress(v[j], Dv);
        ByteEncode4(compressed, ct.AsSpan(320 * K, 128));

        for (var i = 0; i < K; i++)
        {
            Array.Clear(yHat[i]);
            Array.Clear(e1[i]);
        }
        Array.Clear(e2);
        return ct;
    }

    static void KpkeDecrypt(ReadOnlySpan<byte> dkPke, ReadOnlySpan<byte> ct, Span<byte> mOut)
    {
        var sHat = new int[K][];
        for (var i = 0; i < K; i++)
            sHat[i] = ByteDecode12(dkPke.Slice(i * 384, 384));

        var uHat = new int[K][];
        for (var i = 0; i < K; i++)
        {
            uHat[i] = ByteDecode10(ct.Slice(i * 320, 320));
            for (var j = 0; j < N; j++)
                uHat[i][j] = Decompress(uHat[i][j], Du);
            Ntt(uHat[i]);
        }

        var v = ByteDecode4(ct.Slice(320 * K, 128));
        for (var j = 0; j < N; j++)
            v[j] = Decompress(v[j], Dv);

        var inner = new int[N];
        for (var i = 0; i < K; i++)
            MultiplyAccumulateNtt(inner, sHat[i], uHat[i]);
        InvNtt(inner);

        mOut.Clear();
        for (var j = 0; j < N; j++)
        {
            var w = ModQ(v[j] - inner[j]);
            var bit = Compress(w, 1);
            mOut[j >> 3] |= (byte)(bit << (j & 7));
        }

        for (var i = 0; i < K; i++) Array.Clear(sHat[i]);
        Array.Clear(inner);
    }

    // ---- Sampling, NTT, Arithmetic, Encoding -----------------------------------------------------------

    static int[][][] GenerateMatrixA(ReadOnlySpan<byte> rho, bool transposed)
    {
        var matrix = new int[K][][];
        for (var i = 0; i < K; i++)
        {
            matrix[i] = new int[K][];
            for (var j = 0; j < K; j++)
            {
                // FIPS 203 Alg 13: A_hat[i][j] = SampleNTT(rho || j || i).
                // For transposed (A_hat^T)[i][j] = A_hat[j][i] = SampleNTT(rho || i || j).
                matrix[i][j] = transposed ? SampleNtt(rho, (byte)i, (byte)j) : SampleNtt(rho, (byte)j, (byte)i);
            }
        }
        return matrix;
    }

    static int[] SampleNtt(ReadOnlySpan<byte> rho, byte col, byte row)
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
                var d1 = buf[0] | ((buf[1] & 0x0F) << 8);
                var d2 = (buf[1] >> 4) | (buf[2] << 4);
                if (d1 < Q) poly[idx++] = d1;
                if (d2 < Q && idx < N) poly[idx++] = d2;
            }
        }
        finally
        {
            xof.Zero();
        }
        return poly;
    }

    static void PrfEta2(ReadOnlySpan<byte> seed32, byte nonce, Span<byte> output128)
    {
        Span<byte> input = stackalloc byte[33];
        seed32.CopyTo(input);
        input[32] = nonce;
        try
        {
            KeccakManaged.Shake256(input, output128);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }

    static int[] SamplePolyCbd2(ReadOnlySpan<byte> bytes)
    {
        var poly = new int[N];
        for (var i = 0; i < N; i++)
        {
            var bitPos = i * 4;
            var nibble = (bytes[bitPos >> 3] >> (bitPos & 7)) & 0x0F;
            var x = (nibble & 1) + ((nibble >> 1) & 1);
            var y = ((nibble >> 2) & 1) + ((nibble >> 3) & 1);
            poly[i] = ModQ(x - y);
        }
        return poly;
    }

    internal static void Ntt(int[] f)
    {
        var i = 1;
        for (var len = 128; len >= 2; len >>= 1)
        {
            for (var start = 0; start < N; start += 2 * len)
            {
                var zeta = Zetas[i++];
                for (var j = start; j < start + len; j++)
                {
                    var t = (zeta * f[j + len]) % Q;
                    f[j + len] = ModQ(f[j] - t);
                    f[j] = ModQ(f[j] + t);
                }
            }
        }
    }

    internal static void InvNtt(int[] f)
    {
        var i = 127;
        for (var len = 2; len <= 128; len <<= 1)
        {
            for (var start = 0; start < N; start += 2 * len)
            {
                var zeta = Zetas[i--];
                for (var j = start; j < start + len; j++)
                {
                    var t = f[j];
                    f[j] = ModQ(t + f[j + len]);
                    f[j + len] = (zeta * ModQ(f[j + len] - t)) % Q;
                }
            }
        }
        for (var j = 0; j < N; j++)
            f[j] = (f[j] * NttInvScale) % Q;
    }

    static void MultiplyAccumulateNtt(int[] acc, int[] a, int[] b)
    {
        for (var i = 0; i < 128; i++)
        {
            var gamma = Gammas[i];
            var a0 = a[2 * i];
            var a1 = a[2 * i + 1];
            var b0 = b[2 * i];
            var b1 = b[2 * i + 1];
            var c0 = (a0 * b0 + ((a1 * b1) % Q) * gamma) % Q;
            var c1 = (a0 * b1 + a1 * b0) % Q;
            acc[2 * i] = ModQ(acc[2 * i] + c0);
            acc[2 * i + 1] = ModQ(acc[2 * i + 1] + c1);
        }
    }

    static void PolyAddInPlace(int[] dst, int[] src)
    {
        for (var i = 0; i < N; i++)
            dst[i] = ModQ(dst[i] + src[i]);
    }

    internal static int Compress(int x, int d)
    {
        var num = ((ulong)ModQ(x) << d) + 1664UL;
        var quot = (num * CompressBarrettMul) >> 38;
        return (int)(quot & ((1UL << d) - 1UL));
    }

    internal static int Decompress(int y, int d) =>
        (Q * y + (1 << (d - 1))) >> d;

    static int ModQ(int x)
    {
        var r = x % Q;
        return r < 0 ? r + Q : r;
    }

    static void ByteEncode12(ReadOnlySpan<int> f, Span<byte> output)
    {
        for (var i = 0; i < 128; i++)
        {
            var c0 = f[2 * i];
            var c1 = f[2 * i + 1];
            output[3 * i] = (byte)(c0 & 0xFF);
            output[3 * i + 1] = (byte)(((c0 >> 8) & 0x0F) | ((c1 & 0x0F) << 4));
            output[3 * i + 2] = (byte)((c1 >> 4) & 0xFF);
        }
    }

    static int[] ByteDecode12(ReadOnlySpan<byte> input)
    {
        var f = new int[N];
        for (var i = 0; i < 128; i++)
        {
            int b0 = input[3 * i];
            int b1 = input[3 * i + 1];
            int b2 = input[3 * i + 2];
            f[2 * i] = b0 | ((b1 & 0x0F) << 8);
            f[2 * i + 1] = (b1 >> 4) | (b2 << 4);
        }
        return f;
    }

    static void ByteEncode10(ReadOnlySpan<int> f, Span<byte> output)
    {
        for (var i = 0; i < 64; i++)
        {
            var c0 = f[4 * i];
            var c1 = f[4 * i + 1];
            var c2 = f[4 * i + 2];
            var c3 = f[4 * i + 3];
            output[5 * i] = (byte)(c0 & 0xFF);
            output[5 * i + 1] = (byte)(((c0 >> 8) & 0x03) | ((c1 & 0x3F) << 2));
            output[5 * i + 2] = (byte)(((c1 >> 6) & 0x0F) | ((c2 & 0x0F) << 4));
            output[5 * i + 3] = (byte)(((c2 >> 4) & 0x3F) | ((c3 & 0x03) << 6));
            output[5 * i + 4] = (byte)((c3 >> 2) & 0xFF);
        }
    }

    static int[] ByteDecode10(ReadOnlySpan<byte> input)
    {
        var f = new int[N];
        for (var i = 0; i < 64; i++)
        {
            int b0 = input[5 * i];
            int b1 = input[5 * i + 1];
            int b2 = input[5 * i + 2];
            int b3 = input[5 * i + 3];
            int b4 = input[5 * i + 4];
            f[4 * i] = b0 | ((b1 & 0x03) << 8);
            f[4 * i + 1] = (b1 >> 2) | ((b2 & 0x0F) << 6);
            f[4 * i + 2] = (b2 >> 4) | ((b3 & 0x3F) << 4);
            f[4 * i + 3] = (b3 >> 6) | (b4 << 2);
        }
        return f;
    }

    static void ByteEncode4(ReadOnlySpan<int> f, Span<byte> output)
    {
        for (var i = 0; i < 128; i++)
            output[i] = (byte)((f[2 * i] & 0x0F) | ((f[2 * i + 1] & 0x0F) << 4));
    }

    static int[] ByteDecode4(ReadOnlySpan<byte> input)
    {
        var f = new int[N];
        for (var i = 0; i < 128; i++)
        {
            f[2 * i] = input[i] & 0x0F;
            f[2 * i + 1] = (input[i] >> 4) & 0x0F;
        }
        return f;
    }
}
