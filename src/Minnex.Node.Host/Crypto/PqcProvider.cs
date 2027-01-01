using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Minnex.Node.Host.Crypto;

/// <summary>Execution layer selected for Post-Quantum Cryptography primitives.</summary>
public enum PqcBackend
{
    /// <summary>Automatically selects Layer 1 (.NET 10 OS Native) -> Layer 2 (macOS 26+ Apple CryptoKit) -> Layer 3 (Managed C#).</summary>
    Auto = 0,
    /// <summary>Layer 1: .NET 10 System.Security.Cryptography.MLKem / MLDsa (Windows CNG / Linux OpenSSL 3.5+).</summary>
    DotNetNative = 1,
    /// <summary>Layer 2: macOS 26+ native Apple CryptoKit fast-path via libMinnexApplePqc.dylib.</summary>
    AppleCryptoKit = 2,
    /// <summary>Layer 3: Pure-managed C# FIPS 203 ML-KEM-768 and FIPS 204 ML-DSA-65.</summary>
    ManagedFallback = 3,
}

/// <summary>
/// 3-Layer Hybrid Post-Quantum Cryptography provider for Minnex.Node:
/// <list type="number">
/// <item>Layer 1: .NET 10 OS native <see cref="MLKem"/> / <see cref="MLDsa"/> when supported (Windows CNG, Linux OpenSSL 3.5+).</item>
/// <item>Layer 2: macOS 26+ Apple CryptoKit fast-path (<c>libMinnexApplePqc.dylib</c>) probed via <see cref="NativeLibrary.TryLoad"/>.</item>
/// <item>Layer 3: Pure-managed C# FIPS 203 ML-KEM-768, FIPS 204 ML-DSA-65, and RFC 8032 Ed25519.</item>
/// </list>
/// </summary>
public static class PqcProvider
{
    public const int Ed25519RawPublicKeyBytes = 32;
    public const int Ed25519SpkiDerBytes = 44;
    public const int Ed25519SignatureBytes = 64;

    public const int MlDsa65RawPublicKeyBytes = 1952;
    public const int MlDsa65SpkiDerBytes = 1974;
    public const int MlDsa65SignatureBytes = 3309;

    public const int MlKem768RawEkBytes = 1184;
    public const int MlKem768SpkiDerBytes = 1206;
    public const int MlKem768CtBytes = 1088;
    public const int MlKem768SsBytes = 32;

    // Exact ASN.1 SubjectPublicKeyInfo (SPKI) DER prefixes matching Node 24 / OpenSSL 3.5 / RFC 8410 / RFC 9881 / RFC 9935.
    // Ed25519 (OID 1.3.101.112): 12 bytes
    static readonly byte[] Ed25519SpkiPrefix = Convert.FromHexString("302a300506032b6570032100");
    // ML-DSA-65 (OID 2.16.840.1.101.3.4.3.18): 22 bytes
    static readonly byte[] MlDsa65SpkiPrefix = Convert.FromHexString("308207b2300b0609608648016503040312038207a100");
    // ML-KEM-768 (OID 2.16.840.1.101.3.4.4.2): 22 bytes
    static readonly byte[] MlKem768SpkiPrefix = Convert.FromHexString("308204b2300b0609608648016503040402038204a100");

    public static bool IsDotNetMlKemSupported => MLKem.IsSupported;
    public static bool IsDotNetMlDsaSupported => MLDsa.IsSupported;
    public static bool IsAppleCryptoKitAvailable => AppleBridge.IsAvailable;

    public static PqcBackend ActiveMlKemBackend =>
        MLKem.IsSupported ? PqcBackend.DotNetNative
        : AppleBridge.IsAvailable ? PqcBackend.AppleCryptoKit
        : PqcBackend.ManagedFallback;

    public static PqcBackend ActiveMlDsaBackend =>
        MLDsa.IsSupported ? PqcBackend.DotNetNative
        : AppleBridge.IsAvailable ? PqcBackend.AppleCryptoKit
        : PqcBackend.ManagedFallback;

    // ---- SPKI / Raw Public Key Extraction --------------------------------------------------------------

    public static bool TryExtractEd25519RawPublicKey(ReadOnlySpan<byte> rawOrSpki, out byte[] rawKey)
    {
        if (rawOrSpki.Length == Ed25519RawPublicKeyBytes)
        {
            rawKey = rawOrSpki.ToArray();
            return true;
        }
        if (rawOrSpki.Length == Ed25519SpkiDerBytes && rawOrSpki[..Ed25519SpkiPrefix.Length].SequenceEqual(Ed25519SpkiPrefix))
        {
            rawKey = rawOrSpki[Ed25519SpkiPrefix.Length..].ToArray();
            return true;
        }
        rawKey = [];
        return false;
    }

    public static bool TryExtractMlDsa65RawPublicKey(ReadOnlySpan<byte> rawOrSpki, out byte[] rawKey)
    {
        if (rawOrSpki.Length == MlDsa65RawPublicKeyBytes)
        {
            rawKey = rawOrSpki.ToArray();
            return true;
        }
        if (rawOrSpki.Length == MlDsa65SpkiDerBytes && rawOrSpki[..MlDsa65SpkiPrefix.Length].SequenceEqual(MlDsa65SpkiPrefix))
        {
            rawKey = rawOrSpki[MlDsa65SpkiPrefix.Length..].ToArray();
            return true;
        }
        rawKey = [];
        return false;
    }

    public static bool TryExtractMlKem768RawEncapsulationKey(ReadOnlySpan<byte> rawOrSpki, out byte[] rawEk)
    {
        if (rawOrSpki.Length == MlKem768RawEkBytes)
        {
            rawEk = rawOrSpki.ToArray();
            return true;
        }
        if (rawOrSpki.Length == MlKem768SpkiDerBytes && rawOrSpki[..MlKem768SpkiPrefix.Length].SequenceEqual(MlKem768SpkiPrefix))
        {
            rawEk = rawOrSpki[MlKem768SpkiPrefix.Length..].ToArray();
            return true;
        }
        rawEk = [];
        return false;
    }

    public static byte[] WrapEd25519Spki(ReadOnlySpan<byte> rawKey32)
    {
        if (rawKey32.Length != Ed25519RawPublicKeyBytes)
            throw new ArgumentException("Ed25519 raw public key must be 32 bytes.", nameof(rawKey32));
        var spki = new byte[Ed25519SpkiDerBytes];
        Ed25519SpkiPrefix.CopyTo(spki, 0);
        rawKey32.CopyTo(spki.AsSpan(Ed25519SpkiPrefix.Length));
        return spki;
    }

    public static byte[] WrapMlDsa65Spki(ReadOnlySpan<byte> rawKey1952)
    {
        if (rawKey1952.Length != MlDsa65RawPublicKeyBytes)
            throw new ArgumentException("ML-DSA-65 raw public key must be 1952 bytes.", nameof(rawKey1952));
        var spki = new byte[MlDsa65SpkiDerBytes];
        MlDsa65SpkiPrefix.CopyTo(spki, 0);
        rawKey1952.CopyTo(spki.AsSpan(MlDsa65SpkiPrefix.Length));
        return spki;
    }

    public static byte[] WrapMlKem768Spki(ReadOnlySpan<byte> rawEk1184)
    {
        if (rawEk1184.Length != MlKem768RawEkBytes)
            throw new ArgumentException("ML-KEM-768 raw encapsulation key must be 1184 bytes.", nameof(rawEk1184));
        var spki = new byte[MlKem768SpkiDerBytes];
        MlKem768SpkiPrefix.CopyTo(spki, 0);
        rawEk1184.CopyTo(spki.AsSpan(MlKem768SpkiPrefix.Length));
        return spki;
    }

    // ---- Ed25519 ---------------------------------------------------------------------------------------

    /// <summary>Verifies an RFC 8032 Ed25519 signature accepting either 32-byte raw or 44-byte SPKI DER public key.</summary>
    public static bool VerifyEd25519(ReadOnlySpan<byte> publicKeyRawOrSpki, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != Ed25519SignatureBytes) return false;
        if (!TryExtractEd25519RawPublicKey(publicKeyRawOrSpki, out var rawKey)) return false;
        return Ed25519Managed.Verify(rawKey, message, signature);
    }

    // ---- ML-DSA-65 (3-Layer Dispatch) ------------------------------------------------------------------

    /// <summary>
    /// Verifies a FIPS 204 ML-DSA-65 pure signature (empty context) accepting either 1,952-byte raw
    /// or 1,974-byte SPKI DER public key across the 3-layer backend stack.
    /// </summary>
    public static bool VerifyMlDsa65(
        ReadOnlySpan<byte> publicKeyRawOrSpki,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature,
        PqcBackend backend = PqcBackend.Auto)
    {
        if (signature.Length != MlDsa65SignatureBytes) return false;
        if (!TryExtractMlDsa65RawPublicKey(publicKeyRawOrSpki, out var rawKey)) return false;

        var chosen = ResolveMlDsaBackend(backend);
        switch (chosen)
        {
            case PqcBackend.DotNetNative:
                using (var dsa = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa65, rawKey))
                    return dsa.VerifyData(message, signature);

            case PqcBackend.AppleCryptoKit:
                return AppleBridge.TryVerifyMlDsa65(rawKey, message, signature, out var valid)
                    ? valid
                    : MlDsa65Managed.Verify(rawKey, message, signature);

            default:
                return MlDsa65Managed.Verify(rawKey, message, signature);
        }
    }

    // ---- ML-KEM-768 (3-Layer Dispatch) -----------------------------------------------------------------

    /// <summary>Generates an ML-KEM-768 keypair (ek: 1184 B, dk: 2400 B) and optional 64-byte FIPS 203 seed.</summary>
    public static (byte[] EncapsulationKey, byte[] DecapsulationKey, byte[] Seed) MlKem768KeyGen(PqcBackend backend = PqcBackend.Auto)
    {
        var chosen = ResolveMlKemBackend(backend);
        if (chosen == PqcBackend.DotNetNative)
        {
            using var kem = MLKem.GenerateKey(MLKemAlgorithm.MLKem768);
            return (kem.ExportEncapsulationKey(), kem.ExportDecapsulationKey(), kem.ExportPrivateSeed());
        }
        return MlKem768Managed.KeyGenWithSeed();
    }

    /// <summary>
    /// Validates and encapsulates against an ML-KEM-768 encapsulation key (1,184-byte raw or 1,206-byte SPKI DER).
    /// Always enforces FIPS 203 §7.2 modulus check (&lt; 3329) before invoking any backend.
    /// </summary>
    public static (byte[] Ciphertext, byte[] SharedSecret) MlKem768Encapsulate(
        ReadOnlySpan<byte> ekRawOrSpki,
        PqcBackend backend = PqcBackend.Auto)
    {
        if (!TryExtractMlKem768RawEncapsulationKey(ekRawOrSpki, out var rawEk) || !MlKem768Managed.IsValidEncapsulationKey(rawEk))
            throw new CryptographicException("Invalid ML-KEM-768 encapsulation key (length or modulus check failed).");

        var chosen = ResolveMlKemBackend(backend);
        switch (chosen)
        {
            case PqcBackend.DotNetNative:
                using (var kem = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, rawEk))
                {
                    var ct = new byte[MlKem768CtBytes];
                    var ss = new byte[MlKem768SsBytes];
                    kem.Encapsulate(ct, ss);
                    return (ct, ss);
                }

            case PqcBackend.AppleCryptoKit:
                if (AppleBridge.TryMlKem768Encapsulate(rawEk, out var appleCt, out var appleSs))
                    return (appleCt, appleSs);
                return MlKem768Managed.Encaps(rawEk);

            default:
                return MlKem768Managed.Encaps(rawEk);
        }
    }

    /// <summary>
    /// Decapsulates an ML-KEM-768 ciphertext (1,088 B) using either a 2,400-byte raw decapsulation key
    /// or a 64-byte FIPS 203 private seed (d || z).
    /// </summary>
    public static byte[] MlKem768Decapsulate(
        ReadOnlySpan<byte> decapsulationKeyOrSeed,
        ReadOnlySpan<byte> ciphertext,
        PqcBackend backend = PqcBackend.Auto)
    {
        if (ciphertext.Length != MlKem768CtBytes)
            throw new CryptographicException($"Invalid ML-KEM-768 ciphertext length (expected {MlKem768CtBytes}).");

        var isSeed = decapsulationKeyOrSeed.Length == MlKem768Managed.SeedBytes;
        var isFullDk = decapsulationKeyOrSeed.Length == MlKem768Managed.DecapsulationKeyBytes;
        if (!isSeed && !isFullDk)
            throw new CryptographicException("ML-KEM-768 decapsulation key must be 2400 bytes or a 64-byte seed.");

        var chosen = ResolveMlKemBackend(backend);
        switch (chosen)
        {
            case PqcBackend.DotNetNative:
                using (var kem = isSeed
                    ? MLKem.ImportPrivateSeed(MLKemAlgorithm.MLKem768, decapsulationKeyOrSeed)
                    : MLKem.ImportDecapsulationKey(MLKemAlgorithm.MLKem768, decapsulationKeyOrSeed))
                {
                    var ss = new byte[MlKem768SsBytes];
                    kem.Decapsulate(ciphertext, ss);
                    return ss;
                }

            case PqcBackend.AppleCryptoKit:
                if (isSeed && AppleBridge.TryMlKem768DecapsulateSeed(decapsulationKeyOrSeed, ciphertext, out var appleSs))
                    return appleSs;
                return isSeed
                    ? MlKem768Managed.DecapsFromSeed(decapsulationKeyOrSeed, ciphertext)
                    : MlKem768Managed.Decaps(decapsulationKeyOrSeed, ciphertext);

            default:
                return isSeed
                    ? MlKem768Managed.DecapsFromSeed(decapsulationKeyOrSeed, ciphertext)
                    : MlKem768Managed.Decaps(decapsulationKeyOrSeed, ciphertext);
        }
    }

    static PqcBackend ResolveMlKemBackend(PqcBackend requested) => requested switch
    {
        PqcBackend.Auto => ActiveMlKemBackend,
        PqcBackend.DotNetNative when !MLKem.IsSupported => throw new PlatformNotSupportedException("Native .NET 10 MLKem is not supported on this OS."),
        PqcBackend.AppleCryptoKit when !AppleBridge.IsAvailable => throw new PlatformNotSupportedException("Apple CryptoKit ML-KEM-768 fast-path is not available."),
        _ => requested,
    };

    static PqcBackend ResolveMlDsaBackend(PqcBackend requested) => requested switch
    {
        PqcBackend.Auto => ActiveMlDsaBackend,
        PqcBackend.DotNetNative when !MLDsa.IsSupported => throw new PlatformNotSupportedException("Native .NET 10 MLDsa is not supported on this OS."),
        PqcBackend.AppleCryptoKit when !AppleBridge.IsAvailable => throw new PlatformNotSupportedException("Apple CryptoKit ML-DSA-65 fast-path is not available."),
        _ => requested,
    };

    // ---- Layer 2: Dynamic NativeLibrary loader for libMinnexApplePqc.dylib (macOS 26+) -----------------

    static unsafe class AppleBridge
    {
        const string LibraryName = "libMinnexApplePqc.dylib";

        static readonly nint _handle;
        static readonly delegate* unmanaged[Cdecl]<int> _availableFn;
        static readonly delegate* unmanaged[Cdecl]<byte*, int, byte*, int, byte*, int, int> _encapsFn;
        static readonly delegate* unmanaged[Cdecl]<byte*, int, byte*, int, byte*, int, int> _decapsFn;
        static readonly delegate* unmanaged[Cdecl]<byte*, int, byte*, int, byte*, int, int> _verifyFn;

        public static bool IsAvailable { get; }

        static AppleBridge()
        {
            if (!OperatingSystem.IsMacOS())
                return;

            var handle = TryLoadLibrary();
            if (handle == nint.Zero)
                return;

            if (NativeLibrary.TryGetExport(handle, "minnex_apple_pqc_available", out var availPtr)
                && NativeLibrary.TryGetExport(handle, "minnex_apple_mlkem768_encaps", out var encapsPtr)
                && NativeLibrary.TryGetExport(handle, "minnex_apple_mlkem768_decaps", out var decapsPtr)
                && NativeLibrary.TryGetExport(handle, "minnex_apple_mldsa65_verify", out var verifyPtr))
            {
                _handle = handle;
                _availableFn = (delegate* unmanaged[Cdecl]<int>)availPtr;
                _encapsFn = (delegate* unmanaged[Cdecl]<byte*, int, byte*, int, byte*, int, int>)encapsPtr;
                _decapsFn = (delegate* unmanaged[Cdecl]<byte*, int, byte*, int, byte*, int, int>)decapsPtr;
                _verifyFn = (delegate* unmanaged[Cdecl]<byte*, int, byte*, int, byte*, int, int>)verifyPtr;
                try
                {
                    IsAvailable = _availableFn() == 1;
                }
                catch
                {
                    IsAvailable = false;
                }
            }
            else
            {
                NativeLibrary.Free(handle);
            }
        }

        static nint TryLoadLibrary()
        {
            var baseCandidate = Path.Combine(AppContext.BaseDirectory, LibraryName);
            if (File.Exists(baseCandidate) && NativeLibrary.TryLoad(baseCandidate, out var h))
                return h;
            if (NativeLibrary.TryLoad(LibraryName, typeof(PqcProvider).Assembly, DllImportSearchPath.ApplicationDirectory, out var loaded))
                return loaded;
            return nint.Zero;
        }

        public static bool TryMlKem768Encapsulate(ReadOnlySpan<byte> rawEk, out byte[] ct, out byte[] ss)
        {
            ct = [];
            ss = [];
            if (!IsAvailable || _encapsFn == null || rawEk.Length != MlKem768RawEkBytes)
                return false;

            var ctBuf = new byte[MlKem768CtBytes];
            var ssBuf = new byte[MlKem768SsBytes];
            fixed (byte* ekPtr = rawEk)
            fixed (byte* ctPtr = ctBuf)
            fixed (byte* ssPtr = ssBuf)
            {
                var rc = _encapsFn(ekPtr, rawEk.Length, ctPtr, ctBuf.Length, ssPtr, ssBuf.Length);
                if (rc == 0)
                {
                    ct = ctBuf;
                    ss = ssBuf;
                    return true;
                }
            }
            CryptographicOperations.ZeroMemory(ssBuf);
            return false;
        }

        public static bool TryMlKem768DecapsulateSeed(ReadOnlySpan<byte> seed64, ReadOnlySpan<byte> ct, out byte[] ss)
        {
            ss = [];
            if (!IsAvailable || _decapsFn == null || seed64.Length != MlKem768Managed.SeedBytes || ct.Length != MlKem768CtBytes)
                return false;

            var ssBuf = new byte[MlKem768SsBytes];
            fixed (byte* seedPtr = seed64)
            fixed (byte* ctPtr = ct)
            fixed (byte* ssPtr = ssBuf)
            {
                var rc = _decapsFn(seedPtr, seed64.Length, ctPtr, ct.Length, ssPtr, ssBuf.Length);
                if (rc == 0)
                {
                    ss = ssBuf;
                    return true;
                }
            }
            CryptographicOperations.ZeroMemory(ssBuf);
            return false;
        }

        public static bool TryVerifyMlDsa65(ReadOnlySpan<byte> rawPk, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, out bool valid)
        {
            valid = false;
            if (!IsAvailable || _verifyFn == null || rawPk.Length != MlDsa65RawPublicKeyBytes || signature.Length != MlDsa65SignatureBytes)
                return false;

            fixed (byte* pkPtr = rawPk)
            fixed (byte* msgPtr = message)
            fixed (byte* sigPtr = signature)
            {
                var rc = _verifyFn(pkPtr, rawPk.Length, message.IsEmpty ? null : msgPtr, message.Length, sigPtr, signature.Length);
                if (rc == 1)
                {
                    valid = true;
                    return true;
                }
                if (rc == 0)
                {
                    valid = false;
                    return true;
                }
                return false;
            }
        }
    }
}
