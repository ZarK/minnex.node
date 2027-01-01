using System.Numerics;
using System.Security.Cryptography;

namespace Minnex.Node.Host.Crypto;

/// <summary>
/// Audited pure-managed RFC 8032 Ed25519 signature verifier.
/// Enforces strict canonical S (&lt; L), canonical point encoding (y &lt; p, non-negative zero),
/// and rejects small-order public keys and commitment points ([8]P == O).
/// </summary>
public static class Ed25519Managed
{
    public const int PublicKeyBytes = 32;
    public const int SignatureBytes = 64;

    // p = 2^255 - 19
    static readonly BigInteger P = ParseHexBE("7fffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffed");
    // L = 2^252 + 27742317777372353535851937790883648493
    static readonly BigInteger L = ParseHexBE("1000000000000000000000000000000014def9dea2f79cd65812631a5cf5d3ed");
    // d = -121665 / 121666 mod p
    static readonly BigInteger D = ParseHexBE("52036cee2b6ffe738cc740797779e89800700a4d4141d8ab75eb4dca135978a3");
    static readonly BigInteger TwoD = ModP(D * 2);
    // sqrt(-1) = 2^((p - 1) / 4) mod p
    static readonly BigInteger SqrtM1 = ParseHexBE("2b8324804fc1df0b2b4d00993dfbd7a72f431806ad2fe478c4ee1b274a0ea0b0");
    // (p - 5) / 8
    static readonly BigInteger PMinus5Div8 = (P - 5) >> 3;

    // Base point B (RFC 8032 §5.1)
    static readonly ExtPoint BasePoint = MakeBasePoint();

    readonly record struct ExtPoint(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T)
    {
        public static readonly ExtPoint Identity = new(BigInteger.Zero, BigInteger.One, BigInteger.One, BigInteger.Zero);
    }

    static ExtPoint MakeBasePoint()
    {
        var bx = ParseHexBE("216936d3cd6e53fec0a4e231fdd6dc5c692cc7609525a7b2c9562d608f25d51a");
        var by = ParseHexBE("6666666666666666666666666666666666666666666666666666666666666658");
        return new ExtPoint(bx, by, BigInteger.One, ModP(bx * by));
    }

    /// <summary>
    /// Verifies an RFC 8032 pure Ed25519 signature over <paramref name="message"/>.
    /// Rejects malformed keys, non-canonical S &gt;= L, non-canonical coordinates, and small-order points.
    /// </summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeyBytes || signature.Length != SignatureBytes)
            return false;

        var rBytes = signature[..32];
        var sBytes = signature[32..];

        // RFC 8032 §5.1.7: S must be strictly less than L (canonical scalar).
        var s = new BigInteger(sBytes, isUnsigned: true, isBigEndian: false);
        if (s >= L)
            return false;

        if (!TryDecodePoint(publicKey, out var aPoint))
            return false;
        if (!TryDecodePoint(rBytes, out var rPoint))
            return false;

        // Reject small-order points (order 1, 2, 4, or 8) for both A and R.
        if (IsSmallOrder(aPoint) || IsSmallOrder(rPoint))
            return false;

        // k = SHA512(R || A || M) mod L
        Span<byte> hram = stackalloc byte[64];
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA512))
        {
            hasher.AppendData(rBytes);
            hasher.AppendData(publicKey);
            hasher.AppendData(message);
            hasher.GetHashAndReset(hram);
        }
        var k = new BigInteger(hram, isUnsigned: true, isBigEndian: false) % L;

        // Verify [S]B == R + [k]A
        var lhs = ScalarMultiply(BasePoint, s);
        var rhs = Add(rPoint, ScalarMultiply(aPoint, k));
        return PointsEqual(lhs, rhs);
    }

    static bool TryDecodePoint(ReadOnlySpan<byte> encoded, out ExtPoint point)
    {
        point = ExtPoint.Identity;
        if (encoded.Length != 32) return false;

        Span<byte> yBuf = stackalloc byte[32];
        encoded.CopyTo(yBuf);
        var sign = (yBuf[31] >> 7) & 1;
        yBuf[31] &= 0x7F;

        var y = new BigInteger(yBuf, isUnsigned: true, isBigEndian: false);
        // Reject non-canonical y >= p.
        if (y >= P) return false;

        var y2 = ModP(y * y);
        var u = ModP(y2 - 1);
        var v = ModP(D * y2 + 1);
        var v3 = ModP(ModP(v * v) * v);
        var v7 = ModP(ModP(v3 * v3) * v);

        // Candidate x = u * v^3 * (u * v^7)^((p - 5) / 8) mod p
        var x = ModP(ModP(u * v3) * BigInteger.ModPow(ModP(u * v7), PMinus5Div8, P));
        var vx2 = ModP(v * ModP(x * x));
        if (vx2 != u)
        {
            if (vx2 == ModP(P - u))
                x = ModP(x * SqrtM1);
            else
                return false;
        }

        // RFC 8032 §5.1.3: if x == 0 and sign == 1, decoding fails.
        if (x.IsZero && sign == 1)
            return false;

        var isOdd = !x.IsEven;
        if (isOdd != (sign == 1))
            x = P - x;

        point = new ExtPoint(x, y, BigInteger.One, ModP(x * y));
        return true;
    }

    static bool IsSmallOrder(ExtPoint p)
    {
        // Multiply by cofactor 8 via 3 doublings; any 1, 2, 4, or 8-torsion point reaches Identity.
        var p2 = Add(p, p);
        var p4 = Add(p2, p2);
        var p8 = Add(p4, p4);
        return PointsEqual(p8, ExtPoint.Identity);
    }

    static bool PointsEqual(ExtPoint p1, ExtPoint p2) =>
        ModP(p1.X * p2.Z) == ModP(p2.X * p1.Z)
        && ModP(p1.Y * p2.Z) == ModP(p2.Y * p1.Z);

    // Complete unified twisted Edwards addition formula for a = -1 (Hisil et al., 2008).
    static ExtPoint Add(ExtPoint p1, ExtPoint p2)
    {
        var a = ModP((p1.Y - p1.X) * (p2.Y - p2.X));
        var b = ModP((p1.Y + p1.X) * (p2.Y + p2.X));
        var c = ModP(ModP(p1.T * TwoD) * p2.T);
        var d = ModP(2 * ModP(p1.Z * p2.Z));
        var e = ModP(b - a);
        var f = ModP(d - c);
        var g = ModP(d + c);
        var h = ModP(b + a);
        return new ExtPoint(ModP(e * f), ModP(g * h), ModP(f * g), ModP(e * h));
    }

    static ExtPoint ScalarMultiply(ExtPoint point, BigInteger scalar)
    {
        var acc = ExtPoint.Identity;
        var addend = point;
        var k = scalar;
        while (!k.IsZero)
        {
            if (!k.IsEven)
                acc = Add(acc, addend);
            addend = Add(addend, addend);
            k >>= 1;
        }
        return acc;
    }

    static BigInteger ModP(BigInteger value)
    {
        var r = value % P;
        return r.Sign < 0 ? r + P : r;
    }

    static BigInteger ParseHexBE(string hex) =>
        new(Convert.FromHexString(hex), isUnsigned: true, isBigEndian: true);
}
