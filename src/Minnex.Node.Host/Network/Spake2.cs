using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Minnex.Node.Host.Crypto;

namespace Minnex.Node.Host.Network;

/// <summary>
/// RFC 9382 SPAKE2 password-authenticated key agreement over NIST P-256 (v1) and
/// hybrid post-quantum SPAKE2 (P-256) + FIPS 203 ML-KEM-768 (<c>minnex-pair-v2</c>).
/// Proves both sides hold the same 8-character pairing code without transmitting the code over the wire.
/// </summary>
public static class Spake2
{
    public const string DefaultClientIdentity = "minnex-client";
    public const string DefaultServerIdentity = "minnex-node";
    public const string PairingProtocolV1 = "minnex-pair-v1";
    public const string PairingProtocolV2 = "minnex-pair-v2";
    public static readonly string[] SupportedPairingProtocols = [PairingProtocolV2, PairingProtocolV1];

    public const int MlKem768EkBytes = MlKem768Managed.EncapsulationKeyBytes;
    public const int MlKem768CtBytes = MlKem768Managed.CiphertextBytes;
    public const int MlKem768SsBytes = MlKem768Managed.SharedSecretBytes;

    const string PairingV2ConfirmClientInfo = "minnex-pair-v2-confirm-client";
    const string PairingV2ConfirmServerInfo = "minnex-pair-v2-confirm-server";
    const string PairingV2SealKeyInfo = "minnex-pair-v2-seal-key";
    const string PairingSealV2Info = "minnex-pair-seal-v2";

    static readonly BigInteger P = ParseHex("ffffffff00000001000000000000000000000000ffffffffffffffffffffffff");
    static readonly BigInteger A = P - 3;
    static readonly BigInteger B = ParseHex("5ac635d8aa3a93e7b3ebbd55769886bc651d06b0cc53b0f63bce3c3e27d2604b");
    static readonly BigInteger N = ParseHex("ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551");
    static readonly BigInteger SqrtExp = (P + 1) >> 2;

    static readonly EcPoint G = new(
        ParseHex("6b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c296"),
        ParseHex("4fe342e2fe1a7f9b8ee7eb4a7c0f9e162bce33576b315ececbb6406837bf51f5"),
        false);

    // RFC 9382 Section 4 P-256 M and N points (compressed SEC1 encoding).
    static readonly EcPoint M = DecompressPoint("02886e2f97ace46e55ba9dd7242579f2993b64e16ef3dcab95afd497333d8fa12f");
    static readonly EcPoint NPoint = DecompressPoint("03d8bbd6c639c62937b04d997f38c3770719c629d7014d49a24b4f98baa1292b49");

    readonly record struct EcPoint(BigInteger X, BigInteger Y, bool IsInfinity)
    {
        public static readonly EcPoint Infinity = new(BigInteger.Zero, BigInteger.Zero, true);
    }

    public sealed record ServerChallenge(
        byte[] PublicShareB,
        byte[] ExpectedClientConfirmation,
        byte[] ServerConfirmation,
        byte[] SharedKey);

    public sealed record ClientSession(
        BigInteger PrivateScalarX,
        BigInteger PasswordScalarW,
        byte[] PublicShareA,
        string ClientIdentity,
        string ServerIdentity);

    public sealed record ClientFinished(
        byte[] ClientConfirmation,
        byte[] ExpectedServerConfirmation,
        byte[] SharedKey);

    public sealed record ClientSessionV2(
        BigInteger PrivateScalarX,
        BigInteger PasswordScalarW,
        byte[] PublicShareA,
        byte[] MlKem768Ek,
        byte[] MlKem768Dk,
        byte[] MlKem768Seed,
        string ClientIdentity,
        string ServerIdentity) : IDisposable
    {
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(MlKem768Dk);
            CryptographicOperations.ZeroMemory(MlKem768Seed);
        }
    }

    public sealed record ServerChallengeV2(
        byte[] PublicShareB,
        byte[] MlKem768Ct,
        byte[] ExpectedClientConfirmation,
        byte[] ServerConfirmation,
        byte[] SealKey,
        string BoundTlsCertSha256) : IDisposable
    {
        public void Dispose() => CryptographicOperations.ZeroMemory(SealKey);
    }

    public sealed record ClientFinishedV2(
        byte[] ClientConfirmation,
        byte[] ExpectedServerConfirmation,
        byte[] SealKey,
        string BoundTlsCertSha256) : IDisposable
    {
        public void Dispose() => CryptographicOperations.ZeroMemory(SealKey);
    }

    /// <summary>
    /// Hybrid v2 client step 1: generates ephemeral P-256 SPAKE2 share pA and fresh FIPS 203 ML-KEM-768 keypair.
    /// </summary>
    public static ClientSessionV2 StartClientV2(
        string pairingCode,
        string clientIdentity = DefaultClientIdentity,
        string serverIdentity = DefaultServerIdentity,
        PqcBackend backend = PqcBackend.Auto)
    {
        var w = DerivePasswordScalar(pairingCode);
        var x = RandomScalar();
        var pA = Add(Multiply(G, x), Multiply(M, w));
        var (ek, dk, seed) = PqcProvider.MlKem768KeyGen(backend);
        return new ClientSessionV2(x, w, EncodeUncompressed(pA), ek, dk, seed, clientIdentity, serverIdentity);
    }

    /// <summary>
    /// Hybrid v2 server step 1: validates pA and mlkem768Ek (including FIPS 203 §7.2 modulus check),
    /// computes SPAKE2 + ML-KEM-768.Encaps(mlkem768Ek), and derives (kcA, kcB, sealKey) over transcript_v2.
    /// </summary>
    public static ServerChallengeV2 RespondServerV2(
        string pairingCode,
        byte[] publicShareA,
        byte[] mlkem768Ek,
        string tlsCertSha256,
        string clientIdentity = DefaultClientIdentity,
        string serverIdentity = DefaultServerIdentity,
        PqcBackend backend = PqcBackend.Auto)
    {
        if (!IsSha256Hex(tlsCertSha256))
            throw new CryptographicException("tlsCertSha256 must be a 64-character lowercase hex SHA-256.");
        if (mlkem768Ek is null || !MlKem768Managed.IsValidEncapsulationKey(mlkem768Ek))
            throw new CryptographicException("Invalid ML-KEM-768 encapsulation key.");

        var pA = DecodeUncompressed(publicShareA);
        var w = DerivePasswordScalar(pairingCode);
        var y = RandomScalar();
        var pB = Add(Multiply(G, y), Multiply(NPoint, w));
        var pBBytes = EncodeUncompressed(pB);

        var unblindedA = Add(pA, Negate(Multiply(M, w)));
        var k = Multiply(unblindedA, y);
        if (k.IsInfinity) throw new CryptographicException("Invalid SPAKE2 shared point.");

        var (ct, mlkemSs) = PqcProvider.MlKem768Encapsulate(mlkem768Ek, backend);
        try
        {
            var (cA, cB, sealKey) = DeriveV2Keys(
                clientIdentity,
                serverIdentity,
                publicShareA,
                pBBytes,
                EncodeUncompressed(k),
                EncodeScalar(w),
                mlkem768Ek,
                ct,
                mlkemSs,
                tlsCertSha256);
            return new ServerChallengeV2(pBBytes, ct, cA, cB, sealKey, tlsCertSha256);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mlkemSs);
        }
    }

    /// <summary>
    /// Hybrid v2 client step 2: validates pB and mlkem768Ct, decapsulates ML-KEM-768 shared secret,
    /// and derives (cA, expected cB, sealKey) bound to tlsCertSha256.
    /// </summary>
    public static ClientFinishedV2 FinishClientV2(
        ClientSessionV2 session,
        byte[] publicShareB,
        byte[] mlkem768Ct,
        string tlsCertSha256,
        PqcBackend backend = PqcBackend.Auto)
    {
        if (!IsSha256Hex(tlsCertSha256))
            throw new CryptographicException("tlsCertSha256 must be a 64-character lowercase hex SHA-256.");
        if (mlkem768Ct is null || mlkem768Ct.Length != MlKem768CtBytes)
            throw new CryptographicException($"Invalid ML-KEM-768 ciphertext length (expected {MlKem768CtBytes} bytes).");

        var pB = DecodeUncompressed(publicShareB);
        var unblindedB = Add(pB, Negate(Multiply(NPoint, session.PasswordScalarW)));
        var k = Multiply(unblindedB, session.PrivateScalarX);
        if (k.IsInfinity) throw new CryptographicException("Invalid SPAKE2 shared point.");

        var keyMaterial = session.MlKem768Seed.Length == MlKem768Managed.SeedBytes ? session.MlKem768Seed : session.MlKem768Dk;
        var mlkemSs = PqcProvider.MlKem768Decapsulate(keyMaterial, mlkem768Ct, backend);
        try
        {
            var (cA, cB, sealKey) = DeriveV2Keys(
                session.ClientIdentity,
                session.ServerIdentity,
                session.PublicShareA,
                publicShareB,
                EncodeUncompressed(k),
                EncodeScalar(session.PasswordScalarW),
                session.MlKem768Ek,
                mlkem768Ct,
                mlkemSs,
                tlsCertSha256);
            return new ClientFinishedV2(cA, cB, sealKey, tlsCertSha256);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mlkemSs);
        }
    }

    /// <summary>
    /// Seals a paired-device bearer token under the 32-byte <c>minnex-pair-v2</c> <paramref name="sealKey"/>
    /// using AES-256-GCM bound to <c>BuildTranscript("minnex-pair-seal-v2", sessionId, tlsCertSha256)</c>.
    /// Output: base64(nonce(12) || ciphertext || tag(16)).
    /// </summary>
    public static string SealPairingV2Secret(byte[] sealKey, string sessionId, string tlsCertSha256, string secret)
    {
        ArgumentNullException.ThrowIfNull(sealKey);
        if (sealKey.Length != 32)
            throw new ArgumentException("sealKey must be 32 bytes.", nameof(sealKey));
        if (!IsSha256Hex(tlsCertSha256))
            throw new ArgumentException("tlsCertSha256 must be a 64-character lowercase hex SHA-256.", nameof(tlsCertSha256));

        var plaintext = Encoding.UTF8.GetBytes(secret);
        try
        {
            var output = new byte[SealNonceBytes + plaintext.Length + SealTagBytes];
            var nonce = output.AsSpan(0, SealNonceBytes);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(sealKey, SealTagBytes);
            aes.Encrypt(
                nonce,
                plaintext,
                output.AsSpan(SealNonceBytes, plaintext.Length),
                output.AsSpan(SealNonceBytes + plaintext.Length, SealTagBytes),
                SealV2AssociatedData(sessionId, tlsCertSha256));
            return Convert.ToBase64String(output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>Opens a <c>minnex-pair-v2</c> sealed bearer token. Fails closed on wrong key, session, cert pin, or tamper.</summary>
    public static string OpenPairingV2Secret(byte[] sealKey, string sessionId, string tlsCertSha256, string sealedBase64)
    {
        ArgumentNullException.ThrowIfNull(sealKey);
        if (sealKey.Length != 32)
            throw new CryptographicException("sealKey must be 32 bytes.");
        if (!IsSha256Hex(tlsCertSha256))
            throw new CryptographicException("tlsCertSha256 must be a 64-character lowercase hex SHA-256.");
        byte[] sealedBytes;
        try { sealedBytes = Convert.FromBase64String(sealedBase64 ?? ""); }
        catch (FormatException) { throw new CryptographicException("Sealed pairing secret is not valid base64."); }
        if (sealedBytes.Length < SealNonceBytes + SealTagBytes + 1)
            throw new CryptographicException("Sealed pairing secret is truncated.");

        var cipherLength = sealedBytes.Length - SealNonceBytes - SealTagBytes;
        var plaintext = new byte[cipherLength];
        try
        {
            using var aes = new AesGcm(sealKey, SealTagBytes);
            aes.Decrypt(
                sealedBytes.AsSpan(0, SealNonceBytes),
                sealedBytes.AsSpan(SealNonceBytes, cipherLength),
                sealedBytes.AsSpan(SealNonceBytes + cipherLength, SealTagBytes),
                plaintext,
                SealV2AssociatedData(sessionId, tlsCertSha256));
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    internal static (byte[] ConfirmationA, byte[] ConfirmationB, byte[] SealKey) DeriveV2Keys(
        string idA,
        string idB,
        byte[] pA,
        byte[] pB,
        byte[] kSpake2,
        byte[] wScalar,
        byte[] mlkem768Ek,
        byte[] mlkem768Ct,
        byte[] mlkem768Ss,
        string tlsCertSha256)
    {
        // Classical SPAKE2 Ke = SHA-256(BuildTranscript(idA, idB, pA, pB, K, w))[0..16]
        var spake2Transcript = BuildTranscript(
            Encoding.UTF8.GetBytes(idA),
            Encoding.UTF8.GetBytes(idB),
            pA,
            pB,
            kSpake2,
            wScalar);
        var spake2Ke = SHA256.HashData(spake2Transcript)[..16];

        // Full hybrid v2 transcript matching pairing-v2.ts bit-for-bit.
        var transcriptV2 = BuildTranscript(
            Encoding.ASCII.GetBytes(PairingProtocolV2),
            Encoding.UTF8.GetBytes(idA),
            Encoding.UTF8.GetBytes(idB),
            pA,
            pB,
            kSpake2,
            wScalar,
            mlkem768Ek,
            mlkem768Ct,
            Encoding.ASCII.GetBytes(tlsCertSha256));

        var salt = SHA256.HashData(transcriptV2);
        var ikm = new byte[16 + MlKem768SsBytes];
        byte[]? prk = null;
        byte[]? kcA = null;
        byte[]? kcB = null;
        try
        {
            spake2Ke.CopyTo(ikm, 0);
            mlkem768Ss.CopyTo(ikm, 16);
            prk = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
            kcA = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, Encoding.ASCII.GetBytes(PairingV2ConfirmClientInfo));
            kcB = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, Encoding.ASCII.GetBytes(PairingV2ConfirmServerInfo));
            var sealKey = HKDF.Expand(HashAlgorithmName.SHA256, prk, 32, Encoding.ASCII.GetBytes(PairingV2SealKeyInfo));
            var cA = HMACSHA256.HashData(kcA, transcriptV2);
            var cB = HMACSHA256.HashData(kcB, transcriptV2);
            return (cA, cB, sealKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(spake2Ke);
            CryptographicOperations.ZeroMemory(ikm);
            if (prk is not null) CryptographicOperations.ZeroMemory(prk);
            if (kcA is not null) CryptographicOperations.ZeroMemory(kcA);
            if (kcB is not null) CryptographicOperations.ZeroMemory(kcB);
        }
    }

    static byte[] SealV2AssociatedData(string sessionId, string tlsCertSha256) =>
        BuildTranscript(
            Encoding.ASCII.GetBytes(PairingSealV2Info),
            Encoding.UTF8.GetBytes(sessionId ?? ""),
            Encoding.ASCII.GetBytes(tlsCertSha256));

    /// <summary>Normalizes a pairing code by stripping whitespace and hyphens and uppercasing ASCII letters.</summary>
    public static string NormalizeCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new ArgumentException("Pairing code must not be empty.", nameof(code));
        var sb = new StringBuilder(code.Length);
        foreach (var ch in code)
        {
            if (ch is '-' or ' ' or '\t' or '\r' or '\n') continue;
            sb.Append(char.ToUpperInvariant(ch));
        }
        if (sb.Length == 0)
            throw new ArgumentException("Pairing code must not be empty.", nameof(code));
        return sb.ToString();
    }

    /// <summary>Client (Alice) step 1: generates ephemeral scalar x and blinded share pA = x*G + w*M.</summary>
    public static ClientSession StartClient(
        string pairingCode,
        string clientIdentity = DefaultClientIdentity,
        string serverIdentity = DefaultServerIdentity)
    {
        var w = DerivePasswordScalar(pairingCode);
        var x = RandomScalar();
        var pA = Add(Multiply(G, x), Multiply(M, w));
        return new ClientSession(x, w, EncodeUncompressed(pA), clientIdentity, serverIdentity);
    }

    /// <summary>Server (Bob) step 1: validates pA, generates pB = y*G + w*N, and derives both confirmation MACs.</summary>
    public static ServerChallenge RespondServer(
        string pairingCode,
        byte[] publicShareA,
        string clientIdentity = DefaultClientIdentity,
        string serverIdentity = DefaultServerIdentity)
    {
        var pA = DecodeUncompressed(publicShareA);
        var w = DerivePasswordScalar(pairingCode);
        var y = RandomScalar();
        var pB = Add(Multiply(G, y), Multiply(NPoint, w));
        var pBBytes = EncodeUncompressed(pB);

        var unblindedA = Add(pA, Negate(Multiply(M, w)));
        var k = Multiply(unblindedA, y);
        if (k.IsInfinity) throw new CryptographicException("Invalid SPAKE2 shared point.");

        var (ke, cA, cB) = DeriveTranscriptKeys(clientIdentity, serverIdentity, publicShareA, pBBytes, EncodeUncompressed(k), EncodeScalar(w));
        return new ServerChallenge(pBBytes, cA, cB, ke);
    }

    /// <summary>Client (Alice) step 2: validates pB, computes K = x*(pB - w*N), and returns client confirmation MAC.</summary>
    public static ClientFinished FinishClient(ClientSession session, byte[] publicShareB)
    {
        var pB = DecodeUncompressed(publicShareB);
        var unblindedB = Add(pB, Negate(Multiply(NPoint, session.PasswordScalarW)));
        var k = Multiply(unblindedB, session.PrivateScalarX);
        if (k.IsInfinity) throw new CryptographicException("Invalid SPAKE2 shared point.");

        var (ke, cA, cB) = DeriveTranscriptKeys(
            session.ClientIdentity,
            session.ServerIdentity,
            session.PublicShareA,
            publicShareB,
            EncodeUncompressed(k),
            EncodeScalar(session.PasswordScalarW));
        return new ClientFinished(cA, cB, ke);
    }

    public static bool VerifyConfirmation(byte[] expected, byte[] actual) =>
        expected.Length == 32 && actual.Length == 32 && CryptographicOperations.FixedTimeEquals(expected, actual);

    const string PairingSealInfo = "minnex-pair-seal-v1";
    const int SealNonceBytes = 12;
    const int SealTagBytes = 16;

    /// <summary>True when <paramref name="value"/> is a 64-character lowercase hex SHA-256 digest.</summary>
    public static bool IsSha256Hex(string? value) =>
        value is { Length: 64 } && value.All(ch => ch is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>
    /// Seals the paired-device bearer token under the SPAKE2 session key <paramref name="sessionKey"/> (Ke) with
    /// AES-256-GCM. The TLS certificate digest and handshake session id are bound as associated data, so only the
    /// peer that completed the same SPAKE2 transcript can open it, and only for the same certificate pin.
    /// Output: base64(nonce || ciphertext || tag).
    /// </summary>
    public static string SealPairingSecret(byte[] sessionKey, string sessionId, string tlsCertSha256, string secret)
    {
        ArgumentNullException.ThrowIfNull(sessionKey);
        if (!IsSha256Hex(tlsCertSha256))
            throw new ArgumentException("tlsCertSha256 must be a 64-character lowercase hex SHA-256.", nameof(tlsCertSha256));
        var key = DeriveSealKey(sessionKey);
        var plaintext = Encoding.UTF8.GetBytes(secret);
        var output = new byte[SealNonceBytes + plaintext.Length + SealTagBytes];
        var nonce = output.AsSpan(0, SealNonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, SealTagBytes);
        aes.Encrypt(
            nonce,
            plaintext,
            output.AsSpan(SealNonceBytes, plaintext.Length),
            output.AsSpan(SealNonceBytes + plaintext.Length, SealTagBytes),
            SealAssociatedData(sessionId, tlsCertSha256));
        return Convert.ToBase64String(output);
    }

    /// <summary>
    /// Opens a value from <see cref="SealPairingSecret"/>. Throws <see cref="CryptographicException"/> when the session
    /// key, session id, or certificate digest differ from the sealing side, or when the payload was altered.
    /// </summary>
    public static string OpenPairingSecret(byte[] sessionKey, string sessionId, string tlsCertSha256, string sealedBase64)
    {
        ArgumentNullException.ThrowIfNull(sessionKey);
        if (!IsSha256Hex(tlsCertSha256))
            throw new CryptographicException("tlsCertSha256 must be a 64-character lowercase hex SHA-256.");
        byte[] sealedBytes;
        try { sealedBytes = Convert.FromBase64String(sealedBase64 ?? ""); }
        catch (FormatException) { throw new CryptographicException("Sealed pairing secret is not valid base64."); }
        if (sealedBytes.Length < SealNonceBytes + SealTagBytes + 1)
            throw new CryptographicException("Sealed pairing secret is truncated.");
        var cipherLength = sealedBytes.Length - SealNonceBytes - SealTagBytes;
        var plaintext = new byte[cipherLength];
        using var aes = new AesGcm(DeriveSealKey(sessionKey), SealTagBytes);
        aes.Decrypt(
            sealedBytes.AsSpan(0, SealNonceBytes),
            sealedBytes.AsSpan(SealNonceBytes, cipherLength),
            sealedBytes.AsSpan(SealNonceBytes + cipherLength, SealTagBytes),
            plaintext,
            SealAssociatedData(sessionId, tlsCertSha256));
        return Encoding.UTF8.GetString(plaintext);
    }

    static byte[] DeriveSealKey(byte[] sessionKey) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, sessionKey, outputLength: 32, salt: [], info: Encoding.ASCII.GetBytes(PairingSealInfo));

    static byte[] SealAssociatedData(string sessionId, string tlsCertSha256) =>
        BuildTranscript(
            Encoding.ASCII.GetBytes(PairingSealInfo),
            Encoding.UTF8.GetBytes(sessionId ?? ""),
            Encoding.ASCII.GetBytes(tlsCertSha256));

    static (byte[] Ke, byte[] ConfirmationA, byte[] ConfirmationB) DeriveTranscriptKeys(
        string idA,
        string idB,
        byte[] pA,
        byte[] pB,
        byte[] k,
        byte[] w)
    {
        var transcript = BuildTranscript(
            Encoding.UTF8.GetBytes(idA),
            Encoding.UTF8.GetBytes(idB),
            pA,
            pB,
            k,
            w);
        var hashTT = SHA256.HashData(transcript);
        var ke = hashTT[..16];
        var ka = hashTT[16..];
        var confirmationKeys = HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            ka,
            outputLength: 64,
            salt: [],
            info: Encoding.ASCII.GetBytes("ConfirmationKeys"));
        var kcA = confirmationKeys[..32];
        var kcB = confirmationKeys[32..];
        var cA = HMACSHA256.HashData(kcA, transcript);
        var cB = HMACSHA256.HashData(kcB, transcript);
        return (ke, cA, cB);
    }

    static byte[] BuildTranscript(params byte[][] parts)
    {
        var total = 0;
        foreach (var part in parts) total += 8 + part.Length;
        var buffer = new byte[total];
        var offset = 0;
        foreach (var part in parts)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(offset, 8), (ulong)part.Length);
            offset += 8;
            part.CopyTo(buffer, offset);
            offset += part.Length;
        }
        return buffer;
    }

    static BigInteger DerivePasswordScalar(string pairingCode)
    {
        var normalized = NormalizeCode(pairingCode);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"minnex-spake2-v1:{normalized}"));
        var raw = new BigInteger(digest, isUnsigned: true, isBigEndian: true);
        return (raw % (N - 1)) + 1;
    }

    static BigInteger RandomScalar()
    {
        Span<byte> bytes = stackalloc byte[32];
        while (true)
        {
            RandomNumberGenerator.Fill(bytes);
            var v = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
            if (v >= 1 && v < N) return v;
        }
    }

    static byte[] EncodeScalar(BigInteger scalar)
    {
        var raw = scalar.ToByteArray(isUnsigned: true, isBigEndian: true);
        var output = new byte[32];
        raw.CopyTo(output, 32 - raw.Length);
        return output;
    }

    static byte[] EncodeUncompressed(EcPoint point)
    {
        if (point.IsInfinity) throw new CryptographicException("Cannot encode point at infinity.");
        var output = new byte[65];
        output[0] = 0x04;
        var x = point.X.ToByteArray(isUnsigned: true, isBigEndian: true);
        var y = point.Y.ToByteArray(isUnsigned: true, isBigEndian: true);
        x.CopyTo(output, 1 + (32 - x.Length));
        y.CopyTo(output, 33 + (32 - y.Length));
        return output;
    }

    static EcPoint DecodeUncompressed(byte[] encoded)
    {
        if (encoded is null || encoded.Length != 65 || encoded[0] != 0x04)
            throw new CryptographicException("Invalid P-256 uncompressed point encoding.");
        var x = new BigInteger(encoded.AsSpan(1, 32), isUnsigned: true, isBigEndian: true);
        var y = new BigInteger(encoded.AsSpan(33, 32), isUnsigned: true, isBigEndian: true);
        if (x >= P || y >= P) throw new CryptographicException("P-256 point coordinates out of field range.");
        if (!IsOnCurve(x, y)) throw new CryptographicException("Point is not on NIST P-256.");
        return new EcPoint(x, y, false);
    }

    static EcPoint DecompressPoint(string hex)
    {
        var bytes = Convert.FromHexString(hex);
        if (bytes.Length != 33 || (bytes[0] != 0x02 && bytes[0] != 0x03))
            throw new InvalidOperationException("Invalid compressed point constant.");
        var x = new BigInteger(bytes.AsSpan(1, 32), isUnsigned: true, isBigEndian: true);
        var rhs = Mod(BigInteger.ModPow(x, 3, P) + A * x + B);
        var y = BigInteger.ModPow(rhs, SqrtExp, P);
        if (Mod(y * y) != rhs) throw new InvalidOperationException("Constant point is not on curve.");
        var isOdd = !y.IsEven;
        var wantOdd = bytes[0] == 0x03;
        if (isOdd != wantOdd) y = P - y;
        return new EcPoint(x, y, false);
    }

    static bool IsOnCurve(BigInteger x, BigInteger y) =>
        Mod(y * y) == Mod(BigInteger.ModPow(x, 3, P) + A * x + B);

    static BigInteger Mod(BigInteger value)
    {
        var r = value % P;
        return r.Sign < 0 ? r + P : r;
    }

    static BigInteger ModInverse(BigInteger value) =>
        BigInteger.ModPow(Mod(value), P - 2, P);

    static EcPoint Negate(EcPoint point) =>
        point.IsInfinity ? point : new EcPoint(point.X, Mod(P - point.Y), false);

    static EcPoint Double(EcPoint point)
    {
        if (point.IsInfinity || point.Y.IsZero) return EcPoint.Infinity;
        var slope = Mod((3 * point.X * point.X + A) * ModInverse(2 * point.Y));
        var xr = Mod(slope * slope - 2 * point.X);
        var yr = Mod(slope * (point.X - xr) - point.Y);
        return new EcPoint(xr, yr, false);
    }

    static EcPoint Add(EcPoint left, EcPoint right)
    {
        if (left.IsInfinity) return right;
        if (right.IsInfinity) return left;
        if (left.X == right.X)
        {
            return left.Y == right.Y ? Double(left) : EcPoint.Infinity;
        }
        var slope = Mod((right.Y - left.Y) * ModInverse(right.X - left.X));
        var xr = Mod(slope * slope - left.X - right.X);
        var yr = Mod(slope * (left.X - xr) - left.Y);
        return new EcPoint(xr, yr, false);
    }

    static EcPoint Multiply(EcPoint point, BigInteger scalar)
    {
        var k = scalar % N;
        if (k.Sign < 0) k += N;
        var result = EcPoint.Infinity;
        var addend = point;
        while (!k.IsZero)
        {
            if (!k.IsEven) result = Add(result, addend);
            addend = Double(addend);
            k >>= 1;
        }
        return result;
    }

    static BigInteger ParseHex(string hex) =>
        new(Convert.FromHexString(hex), isUnsigned: true, isBigEndian: true);
}
