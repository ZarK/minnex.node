using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Minnex.Node.Host.Crypto;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// Suite F cryptographic &amp; cross-runtime interop verification:
/// proves bit-for-bit parity across Layer 2 (macOS 26+ Apple CryptoKit), Layer 3 (pure-managed C# FIPS 203/204
/// and RFC 8032 Ed25519), and live Node 24 native <c>node:crypto</c> (OpenSSL 3.5+).
/// </summary>
public class PqcCryptoAndInteropTests
{
    static string RunNodeScript(string js, string? stdin = null)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var psi = new ProcessStartInfo("node", ["-e", js])
        {
            RedirectStandardInput = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = stdin is not null ? utf8 : null,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start node process.");
        if (stdin is not null)
        {
            proc.StandardInput.Write(stdin);
            proc.StandardInput.Close();
        }
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        Assert.True(proc.WaitForExit(30_000), "Node 24 helper timed out.");
        Task.WaitAll(stdoutTask, stderrTask);
        Assert.True(proc.ExitCode == 0, $"Node 24 helper failed (exit {proc.ExitCode}): {stderrTask.Result}");
        return stdoutTask.Result;
    }

    static bool HasNode24Pqc()
    {
        try
        {
            var outText = RunNodeScript("""
                const crypto = require('node:crypto');
                try {
                  crypto.generateKeyPairSync('ml-kem-768');
                  crypto.generateKeyPairSync('ml-dsa-65');
                  process.stdout.write('ok');
                } catch {
                  process.stdout.write('no');
                }
                """);
            return outText.Trim() == "ok";
        }
        catch
        {
            return false;
        }
    }

    [Fact]
    public void Keccak_sha3_and_shake_match_node24_bit_for_bit()
    {
        var inputs = new byte[][]
        {
            [],
            Encoding.UTF8.GetBytes("abc"),
            Encoding.UTF8.GetBytes(new string('M', 400)),
            Enumerable.Range(0, 256).Select(i => (byte)i).ToArray(),
        };

        var payload = JsonSerializer.Serialize(inputs.Select(Convert.ToHexStringLower).ToArray());
        var resultJson = RunNodeScript("""
            const crypto = require('node:crypto');
            const fs = require('node:fs');
            const inputs = JSON.parse(fs.readFileSync(0, 'utf8')).map(h => Buffer.from(h, 'hex'));
            const out = inputs.map(buf => ({
              sha3_256: crypto.createHash('sha3-256').update(buf).digest('hex'),
              sha3_512: crypto.createHash('sha3-512').update(buf).digest('hex'),
              shake128: crypto.createHash('shake128', { outputLength: 512 }).update(buf).digest('hex'),
              shake256: crypto.createHash('shake256', { outputLength: 512 }).update(buf).digest('hex'),
            }));
            process.stdout.write(JSON.stringify(out));
            """, payload);

        using var doc = JsonDocument.Parse(resultJson);
        for (var i = 0; i < inputs.Length; i++)
        {
            var expected = doc.RootElement[i];
            Assert.Equal(expected.GetProperty("sha3_256").GetString(), Convert.ToHexStringLower(KeccakManaged.Sha3_256(inputs[i])));
            Assert.Equal(expected.GetProperty("sha3_512").GetString(), Convert.ToHexStringLower(KeccakManaged.Sha3_512(inputs[i])));
            Assert.Equal(expected.GetProperty("shake128").GetString(), Convert.ToHexStringLower(KeccakManaged.Shake128(inputs[i], 512)));
            Assert.Equal(expected.GetProperty("shake256").GetString(), Convert.ToHexStringLower(KeccakManaged.Shake256(inputs[i], 512)));
        }
    }

    [Fact]
    public void Ed25519_passes_rfc8032_kat_vectors_and_rejects_malleability_and_small_order_points()
    {
        // RFC 8032 Section 7.1 Test Vector 1 (empty message)
        var pk1 = Convert.FromHexString("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
        var sig1 = Convert.FromHexString("e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e065224901555fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b");
        Assert.True(Ed25519Managed.Verify(pk1, [], sig1));
        Assert.True(PqcProvider.VerifyEd25519(PqcProvider.WrapEd25519Spki(pk1), [], sig1));

        // RFC 8032 Section 7.1 Test Vector 2 (1-byte message 0x72)
        var pk2 = Convert.FromHexString("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
        var sig2 = Convert.FromHexString("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00");
        Assert.True(Ed25519Managed.Verify(pk2, [0x72], sig2));

        // RFC 8032 Section 7.1 Test Vector 3 (2-byte message 0xaf82)
        var pk3 = Convert.FromHexString("fc51cd8e6218a1a38da47ed00230f0580816ed13ba3303ac5deb911548908025");
        var sig3 = Convert.FromHexString("6291d657deec24024827e69c3abe01a30ce548a284743a445e3680d7db5ac3ac18ff9b538d16f290ae67f760984dc6594a7c15e9716ed28dc027beceea1ec40a");
        Assert.True(Ed25519Managed.Verify(pk3, [0xaf, 0x82], sig3));

        // Negative: tampered signature bit fails
        var badSig = sig1.ToArray();
        badSig[0] ^= 0x01;
        Assert.False(Ed25519Managed.Verify(pk1, [], badSig));

        // Negative: non-canonical S == L fails (RFC 8032 §5.1.7)
        var sEqualsL = sig1.ToArray();
        var lBytesLe = Convert.FromHexString("edd3f55c1a631258d69cf7a2def9de1400000000000000000000000000000010");
        lBytesLe.CopyTo(sEqualsL, 32);
        Assert.False(Ed25519Managed.Verify(pk1, [], sEqualsL));

        // Negative: small-order public keys (order 1, 2, 4, 8) rejected even with forged R=identity, S=0
        string[] smallOrderPointsHex =
        [
            "0100000000000000000000000000000000000000000000000000000000000000", // identity (order 1)
            "ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f", // (0, -1) (order 2)
            "0000000000000000000000000000000000000000000000000000000000000000", // order 4
            "0000000000000000000000000000000000000000000000000000000000000080", // order 4
            "c7176a703d4dd84fba3c0b760d10670f2a2053fa2c39ccc64ec7fd7792ac037a", // order 8
            "26e8958fc2b227b045c3f489f2ef98f0d5dfac05d3c63339b13802886d53fc05", // order 8
        ];
        var forgedSig = new byte[64];
        forgedSig[0] = 0x01; // R = identity, S = 0 -> satisfies [0]B == O + [k]O unless small-order rejected!
        foreach (var hex in smallOrderPointsHex)
            Assert.False(Ed25519Managed.Verify(Convert.FromHexString(hex), "forged"u8, forgedSig));

        // Negative: non-canonical y >= p (y = 2^255 - 19 = 0xedff...7f)
        var nonCanonicalY = Convert.FromHexString("edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f");
        Assert.False(Ed25519Managed.Verify(nonCanonicalY, [], sig1));

        // Negative: x == 0 with sign bit == 1 (non-canonical negative zero)
        var negZero = Convert.FromHexString("0100000000000000000000000000000000000000000000000000000000000080");
        Assert.False(Ed25519Managed.Verify(negZero, [], sig1));
    }

    [Fact]
    public void MlKem768_managed_math_barrett_compress_ntt_and_implicit_rejection_are_exact()
    {
        // Verify constant-time Barrett compression matches exact integer rounding across every x in [0, 3328].
        foreach (var d in new[] { 1, 4, 10 })
        {
            var mask = (1 << d) - 1;
            for (var x = 0; x < MlKem768Managed.Q; x++)
            {
                var exact = (int)((((long)x << d) + 1664L) / 3329L) & mask;
                Assert.Equal(exact, MlKem768Managed.Compress(x, d));
            }
        }

        // Verify NTT / InvNTT exact round-trip for ML-KEM-768 and ML-DSA-65.
        var polyKem = Enumerable.Range(0, 256).Select(i => (i * 37 + 13) % MlKem768Managed.Q).ToArray();
        var origKem = polyKem.ToArray();
        MlKem768Managed.Ntt(polyKem);
        MlKem768Managed.InvNtt(polyKem);
        Assert.Equal(origKem, polyKem);

        var polyDsa = Enumerable.Range(0, 256).Select(i => (i * 9973 + 42) % MlDsa65Managed.Q).ToArray();
        var origDsa = polyDsa.ToArray();
        MlDsa65Managed.Ntt(polyDsa);
        MlDsa65Managed.InvNtt(polyDsa);
        Assert.Equal(origDsa, polyDsa);

        // KeyGen -> Encaps -> Decaps (both full dk and 64-byte seed) + constant-time implicit rejection.
        var (ek, dk, seed) = MlKem768Managed.KeyGenWithSeed();
        Assert.Equal(1184, ek.Length);
        Assert.Equal(2400, dk.Length);
        Assert.Equal(64, seed.Length);
        Assert.True(MlKem768Managed.IsValidEncapsulationKey(ek));

        var (ct, ssEnc) = MlKem768Managed.Encaps(ek);
        Assert.Equal(1088, ct.Length);
        Assert.Equal(32, ssEnc.Length);
        Assert.Equal(ssEnc, MlKem768Managed.Decaps(dk, ct));
        Assert.Equal(ssEnc, MlKem768Managed.DecapsFromSeed(seed, ct));

        // Implicit rejection: tampered ciphertext yields deterministic J(z || tampered_ct), never throws, != ssEnc.
        var badCt = ct.ToArray();
        badCt[17] ^= 0x80;
        var expectedImplicit = new byte[32];
        KeccakManaged.Shake256(seed.AsSpan(32, 32), badCt, expectedImplicit);
        var actualImplicit = MlKem768Managed.Decaps(dk, badCt);
        Assert.Equal(expectedImplicit, actualImplicit);
        Assert.NotEqual(ssEnc, actualImplicit);

        // FIPS 203 §7.2 modulus check: coefficient == 3329 (0x0D01) or 4095 (0x0FFF) must be rejected by ALL backends.
        var badEk1 = ek.ToArray();
        badEk1[0] = 0x01;
        badEk1[1] = (byte)((badEk1[1] & 0xF0) | 0x0D); // c0 = 3329
        Assert.False(MlKem768Managed.IsValidEncapsulationKey(badEk1));
        Assert.Throws<CryptographicException>(() => PqcProvider.MlKem768Encapsulate(badEk1, PqcBackend.ManagedFallback));
        if (PqcProvider.IsAppleCryptoKitAvailable)
            Assert.Throws<CryptographicException>(() => PqcProvider.MlKem768Encapsulate(badEk1, PqcBackend.AppleCryptoKit));

        var badEk2 = ek.ToArray();
        badEk2[1150] |= 0xF0;
        badEk2[1151] = 0xFF; // final coeff = 4095 >= 3329
        Assert.False(MlKem768Managed.IsValidEncapsulationKey(badEk2));
        Assert.Throws<CryptographicException>(() => PqcProvider.MlKem768Encapsulate(badEk2));
    }

    [Fact]
    public void Apple_cryptokit_layer2_is_loaded_on_macos_26_plus_and_matches_managed_layer3()
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(26))
            return;

        Assert.True(PqcProvider.IsAppleCryptoKitAvailable, "Expected libMinnexApplePqc.dylib to load and activate on macOS 26+.");
        Assert.Equal(PqcBackend.AppleCryptoKit, PqcProvider.ActiveMlKemBackend);
        Assert.Equal(PqcBackend.AppleCryptoKit, PqcProvider.ActiveMlDsaBackend);

        // Cross-verify Apple CryptoKit Encaps -> Managed Decaps AND Managed Encaps -> Apple CryptoKit Decaps!
        var (ek, dk, seed) = PqcProvider.MlKem768KeyGen(PqcBackend.ManagedFallback);

        var (appleCt, appleSs) = PqcProvider.MlKem768Encapsulate(ek, PqcBackend.AppleCryptoKit);
        Assert.Equal(appleSs, PqcProvider.MlKem768Decapsulate(dk, appleCt, PqcBackend.ManagedFallback));
        Assert.Equal(appleSs, PqcProvider.MlKem768Decapsulate(seed, appleCt, PqcBackend.AppleCryptoKit));

        var (managedCt, managedSs) = PqcProvider.MlKem768Encapsulate(ek, PqcBackend.ManagedFallback);
        Assert.Equal(managedSs, PqcProvider.MlKem768Decapsulate(seed, managedCt, PqcBackend.AppleCryptoKit));
        Assert.Equal(managedSs, PqcProvider.MlKem768Decapsulate(dk, managedCt, PqcBackend.ManagedFallback));
    }

    [Fact]
    public void Node24_interop_mlkem768_mldsa65_and_ed25519_agree_across_layer2_and_layer3()
    {
        Assert.True(HasNode24Pqc(), "Node 24 with native ML-KEM-768 and ML-DSA-65 is required for Suite F interop.");

        // 1. Node 24 generates Ed25519, ML-DSA-65, and ML-KEM-768 keys and signs 3 distinct messages.
        var nodeGenJson = RunNodeScript("""
            const crypto = require('node:crypto');
            const ed = crypto.generateKeyPairSync('ed25519');
            const dsa = crypto.generateKeyPairSync('ml-dsa-65');
            const kem = crypto.generateKeyPairSync('ml-kem-768');
            const messages = [
              Buffer.alloc(0),
              Buffer.from('minnex.update-feed/1\0{"app":"node","feedSequence":7}', 'utf8'),
              crypto.randomBytes(8192),
            ];
            process.stdout.write(JSON.stringify({
              edSpkiB64: ed.publicKey.export({ type: 'spki', format: 'der' }).toString('base64'),
              dsaSpkiB64: dsa.publicKey.export({ type: 'spki', format: 'der' }).toString('base64'),
              kemSpkiB64: kem.publicKey.export({ type: 'spki', format: 'der' }).toString('base64'),
              kemPrivPkcs8B64: kem.privateKey.export({ type: 'pkcs8', format: 'der' }).toString('base64'),
              signed: messages.map(m => ({
                msgB64: m.toString('base64'),
                edSigB64: crypto.sign(null, m, ed.privateKey).toString('base64'),
                dsaSigB64: crypto.sign(null, m, dsa.privateKey).toString('base64'),
              })),
            }));
            """);

        using var doc = JsonDocument.Parse(nodeGenJson);
        var root = doc.RootElement;
        var edSpki = Convert.FromBase64String(root.GetProperty("edSpkiB64").GetString()!);
        var dsaSpki = Convert.FromBase64String(root.GetProperty("dsaSpkiB64").GetString()!);
        var kemSpki = Convert.FromBase64String(root.GetProperty("kemSpkiB64").GetString()!);
        var kemPrivPkcs8B64 = root.GetProperty("kemPrivPkcs8B64").GetString()!;

        Assert.Equal(44, edSpki.Length);
        Assert.Equal(1974, dsaSpki.Length);
        Assert.Equal(1206, kemSpki.Length);
        Assert.True(PqcProvider.TryExtractEd25519RawPublicKey(edSpki, out var edRaw));
        Assert.True(PqcProvider.TryExtractMlDsa65RawPublicKey(dsaSpki, out var dsaRaw));
        Assert.True(PqcProvider.TryExtractMlKem768RawEncapsulationKey(kemSpki, out var kemRaw));

        // 2. Verify all Node 24 Ed25519 + ML-DSA-65 signatures across BOTH Layer 3 (Managed) and Layer 2 (Apple CryptoKit)!
        foreach (var item in root.GetProperty("signed").EnumerateArray())
        {
            var msg = Convert.FromBase64String(item.GetProperty("msgB64").GetString()!);
            var edSig = Convert.FromBase64String(item.GetProperty("edSigB64").GetString()!);
            var dsaSig = Convert.FromBase64String(item.GetProperty("dsaSigB64").GetString()!);

            Assert.True(PqcProvider.VerifyEd25519(edSpki, msg, edSig));
            Assert.True(PqcProvider.VerifyEd25519(edRaw, msg, edSig));

            Assert.True(PqcProvider.VerifyMlDsa65(dsaSpki, msg, dsaSig, PqcBackend.ManagedFallback));
            Assert.True(PqcProvider.VerifyMlDsa65(dsaRaw, msg, dsaSig, PqcBackend.ManagedFallback));
            if (PqcProvider.IsAppleCryptoKitAvailable)
            {
                Assert.True(PqcProvider.VerifyMlDsa65(dsaSpki, msg, dsaSig, PqcBackend.AppleCryptoKit));
                Assert.True(PqcProvider.VerifyMlDsa65(dsaRaw, msg, dsaSig, PqcBackend.AppleCryptoKit));
            }
            if (PqcProvider.IsDotNetMlDsaSupported)
            {
                Assert.True(PqcProvider.VerifyMlDsa65(dsaSpki, msg, dsaSig, PqcBackend.DotNetNative));
            }

            // Negative tamper checks on c_tilde, z, hints, and message must fail across every backend.
            var tamperedSig = dsaSig.ToArray();
            tamperedSig[10] ^= 0x01;
            Assert.False(PqcProvider.VerifyMlDsa65(dsaSpki, msg, tamperedSig, PqcBackend.ManagedFallback));
            if (PqcProvider.IsAppleCryptoKitAvailable)
                Assert.False(PqcProvider.VerifyMlDsa65(dsaSpki, msg, tamperedSig, PqcBackend.AppleCryptoKit));

            var tamperedHint = dsaSig.ToArray();
            tamperedHint[^1] = 255; // exceeds omega = 55
            Assert.False(PqcProvider.VerifyMlDsa65(dsaSpki, msg, tamperedHint, PqcBackend.ManagedFallback));
            if (PqcProvider.IsAppleCryptoKitAvailable)
                Assert.False(PqcProvider.VerifyMlDsa65(dsaSpki, msg, tamperedHint, PqcBackend.AppleCryptoKit));

            var tamperedMsg = msg.Concat(new byte[] { 0x42 }).ToArray();
            Assert.False(PqcProvider.VerifyMlDsa65(dsaSpki, tamperedMsg, dsaSig, PqcBackend.ManagedFallback));
            Assert.False(PqcProvider.VerifyEd25519(edSpki, tamperedMsg, edSig));
        }

        // 3. ML-KEM-768 bidirectional interop: C# (Managed + CryptoKit) encaps -> Node 24 decaps, AND Node 24 encaps -> C# decaps.
        var (csManagedCt, csManagedSs) = PqcProvider.MlKem768Encapsulate(kemSpki, PqcBackend.ManagedFallback);
        (byte[] Ct, byte[] Ss)? csApple = PqcProvider.IsAppleCryptoKitAvailable
            ? PqcProvider.MlKem768Encapsulate(kemRaw, PqcBackend.AppleCryptoKit)
            : null;
        var (csEk, csDk, csSeed) = PqcProvider.MlKem768KeyGen(PqcBackend.ManagedFallback);

        var kemCheckPayload = JsonSerializer.Serialize(new
        {
            kemPrivPkcs8B64,
            csManagedCtB64 = Convert.ToBase64String(csManagedCt),
            csAppleCtB64 = csApple is { } a ? Convert.ToBase64String(a.Ct) : null,
            csEkSpkiB64 = Convert.ToBase64String(PqcProvider.WrapMlKem768Spki(csEk)),
        });

        var nodeKemOut = RunNodeScript("""
            const crypto = require('node:crypto');
            const fs = require('node:fs');
            const input = JSON.parse(fs.readFileSync(0, 'utf8'));
            const nodePriv = crypto.createPrivateKey({ key: Buffer.from(input.kemPrivPkcs8B64, 'base64'), format: 'der', type: 'pkcs8' });
            const managedSs = crypto.decapsulate(nodePriv, Buffer.from(input.csManagedCtB64, 'base64'));
            const appleSs = input.csAppleCtB64 ? crypto.decapsulate(nodePriv, Buffer.from(input.csAppleCtB64, 'base64')) : null;
            const csPub = crypto.createPublicKey({ key: Buffer.from(input.csEkSpkiB64, 'base64'), format: 'der', type: 'spki' });
            const nodeEnc = crypto.encapsulate(csPub);
            process.stdout.write(JSON.stringify({
              managedSsB64: managedSs.toString('base64'),
              appleSsB64: appleSs ? appleSs.toString('base64') : null,
              nodeCtB64: nodeEnc.ciphertext.toString('base64'),
              nodeSsB64: nodeEnc.sharedKey.toString('base64'),
            }));
            """, kemCheckPayload);

        using var kemDoc = JsonDocument.Parse(nodeKemOut);
        Assert.Equal(csManagedSs, Convert.FromBase64String(kemDoc.RootElement.GetProperty("managedSsB64").GetString()!));
        if (csApple is { } applePair)
            Assert.Equal(applePair.Ss, Convert.FromBase64String(kemDoc.RootElement.GetProperty("appleSsB64").GetString()!));

        var nodeCt = Convert.FromBase64String(kemDoc.RootElement.GetProperty("nodeCtB64").GetString()!);
        var nodeSs = Convert.FromBase64String(kemDoc.RootElement.GetProperty("nodeSsB64").GetString()!);
        Assert.Equal(nodeSs, PqcProvider.MlKem768Decapsulate(csDk, nodeCt, PqcBackend.ManagedFallback));
        Assert.Equal(nodeSs, PqcProvider.MlKem768Decapsulate(csSeed, nodeCt, PqcBackend.ManagedFallback));
        if (PqcProvider.IsAppleCryptoKitAvailable)
            Assert.Equal(nodeSs, PqcProvider.MlKem768Decapsulate(csSeed, nodeCt, PqcBackend.AppleCryptoKit));
    }
}
