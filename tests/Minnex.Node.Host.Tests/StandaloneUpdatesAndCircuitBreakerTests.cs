using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Minnex.Node.Client;
using Minnex.Node.Host.Crypto;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Packs;
using Minnex.Node.Host.Transports;
using Minnex.Node.Host.Updates;
using Tjalve.Minnex.Storage;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// End-to-end tests for standalone Minnex.Node updates:
/// RFC 8785 JCS parity with Node 24, dual Ed25519 + ML-DSA-65 feed/cert/revocation verification,
/// 5-category effective urgency resolver, 24h + [0, 30m] jitter polling + User-Agent + opt-out,
/// <c>/v1/status</c> DTO forwarding, authenticated <c>POST /node/v1/admin/update</c> (scope check,
/// zero client URL trust, SHA-256 verification, drain, <c>.prev</c> swap &amp; auto-rollback),
/// and the <c>pausePeerListenerUntilUpdated</c> gateway circuit breaker.
/// </summary>
public class StandaloneUpdatesAndCircuitBreakerTests
{
    sealed class Scratch : IAsyncDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mxn-upd-").FullName;
        public NodePaths Paths { get; }
        public string InstallDir { get; }

        public Scratch()
        {
            Paths = new NodePaths(
                Path.Combine(Root, "data"), Path.Combine(Root, "cache"), Path.Combine(Root, "logs"),
                Path.Combine(Root, "state"), Path.Combine(Root, "apps"));
            Paths.EnsureCreated();
            InstallDir = Path.Combine(Root, "install", "node");
            Directory.CreateDirectory(InstallDir);
            File.WriteAllText(Path.Combine(InstallDir, "version.txt"), "0.9.1");
        }

        public ValueTask DisposeAsync()
        {
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return ValueTask.CompletedTask;
        }
    }

    sealed class NoTailscale : ITailscaleCertProvider
    {
        public static readonly NoTailscale Instance = new();
        public (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir) => null;
    }

    sealed class StubRestartVerifier(bool healthy) : IUpdateRestartVerifier
    {
        public int CallCount { get; private set; }
        public string? LastInstallDir { get; private set; }
        public string? LastPrevDir { get; private set; }
        public string? LastTargetVersion { get; private set; }

        public Task<bool> RestartAndVerifyHealthAsync(string installDir, string prevDir, string targetVersion, TimeSpan healthTimeout, CancellationToken ct)
        {
            CallCount++;
            LastInstallDir = installDir;
            LastPrevDir = prevDir;
            LastTargetVersion = targetVersion;
            return Task.FromResult(healthy);
        }
    }

    sealed record SignedTestBundle(
        ColdRootTrustAnchor RootAnchor,
        string FeedJson,
        string RevocationsJson,
        string TimestampJson,
        string RootEdPrivatePem,
        string RootDsaPrivatePem);

    static readonly DateTimeOffset DefaultTestNow = DateTimeOffset.Parse("2027-02-02T00:00:00Z");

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
        using var proc = Process.Start(psi)!;
        if (stdin is not null)
        {
            proc.StandardInput.Write(stdin);
            proc.StandardInput.Close();
        }
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        Assert.True(proc.WaitForExit(30_000), "Node 24 signer helper timed out.");
        Task.WaitAll(stdoutTask, stderrTask);
        Assert.True(proc.ExitCode == 0, $"Node 24 helper failed (exit {proc.ExitCode}): {stderrTask.Result}");
        return stdoutTask.Result;
    }

    /// <summary>
    /// Generates a real hybrid Ed25519 + ML-DSA-65 signed update feed + cert + revocation ledger + TUF timestamp
    /// using Node 24 native <c>node:crypto</c> and the exact RFC 8785 JCS domain-separated format of
    /// <c>@tjalve/minnex-desktop</c> (<c>update-crypto.ts</c>).
    /// </summary>
    static SignedTestBundle SignFeedWithNode24(
        object unsignedFeedPayload,
        object[]? revokedEntries = null,
        int revSequence = 1,
        string certNotBefore = "2027-01-01T00:00:00Z",
        string certNotAfter = "2027-12-31T23:59:59Z",
        string feedKeyId = "release-2027-v1",
        string feedCertPurpose = "update-feed-signing",
        string tsKeyId = "timestamp-2027-v1",
        string tsCertPurpose = "update-timestamp-signing",
        int timestampSequence = 1,
        string timestampPublishedAt = "2027-02-01T12:00:00Z",
        string timestampExpiresAt = "2027-02-08T12:00:00Z",
        string revPublishedAt = "2027-01-10T00:00:00Z",
        string rootNotBefore = "2027-01-01T00:00:00Z",
        string rootNotAfter = "2037-01-01T00:00:00Z",
        string? revExpiresAt = null,
        string? existingRootEdPrivatePem = null,
        string? existingRootDsaPrivatePem = null,
        string? existingRevocationsJson = null)
    {
        var inputJson = JsonSerializer.Serialize(new
        {
            feedBase = unsignedFeedPayload,
            revokedEntries = revokedEntries ?? [],
            revSequence,
            certNotBefore,
            certNotAfter,
            feedKeyId,
            feedCertPurpose,
            tsKeyId,
            tsCertPurpose,
            timestampSequence,
            timestampPublishedAt,
            timestampExpiresAt,
            revPublishedAt,
            revExpiresAt,
            existingRootEdPrivatePem,
            existingRootDsaPrivatePem,
            existingRevocationsJson,
        });

        const string signerJs = """
            const crypto = require('node:crypto');
            const fs = require('node:fs');
            const input = JSON.parse(fs.readFileSync(0, 'utf8'));

            function canonicalizeJcs(v) {
              if (v === null) return 'null';
              if (typeof v === 'boolean') return v ? 'true' : 'false';
              if (typeof v === 'number') return Object.is(v, -0) ? '0' : JSON.stringify(v);
              if (typeof v === 'string') return JSON.stringify(v);
              if (Array.isArray(v)) return '[' + v.map(x => x === undefined ? 'null' : canonicalizeJcs(x)).join(',') + ']';
              const keys = Object.keys(v).filter(k => v[k] !== undefined).sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
              return '{' + keys.map(k => JSON.stringify(k) + ':' + canonicalizeJcs(v[k])).join(',') + '}';
            }

            function signDoc(domain, doc, edPriv, dsaPriv) {
              const copy = {};
              for (const [k, v] of Object.entries(doc)) if (k !== 'signatures') copy[k] = v;
              const signingInput = Buffer.concat([
                Buffer.from(domain, 'ascii'),
                Buffer.from([0x00]),
                Buffer.from(canonicalizeJcs(copy), 'utf8'),
              ]);
              return {
                ed25519: crypto.sign(null, signingInput, edPriv).toString('base64'),
                mldsa65: crypto.sign(null, signingInput, dsaPriv).toString('base64'),
              };
            }

            const rootEdPriv = input.existingRootEdPrivatePem
              ? crypto.createPrivateKey(input.existingRootEdPrivatePem)
              : crypto.generateKeyPairSync('ed25519').privateKey;
            const rootEdPub = crypto.createPublicKey(rootEdPriv);
            const rootDsaPriv = input.existingRootDsaPrivatePem
              ? crypto.createPrivateKey(input.existingRootDsaPrivatePem)
              : crypto.generateKeyPairSync('ml-dsa-65').privateKey;
            const rootDsaPub = crypto.createPublicKey(rootDsaPriv);

            const relEd = crypto.generateKeyPairSync('ed25519');
            const relDsa = crypto.generateKeyPairSync('ml-dsa-65');
            const tsEd = crypto.generateKeyPairSync('ed25519');
            const tsDsa = crypto.generateKeyPairSync('ml-dsa-65');

            function makeCert(keyId, purpose, edPub, dsaPub) {
              const u = {
                format: 'minnex.signing-cert/1',
                keyId,
                issuerRootKeyId: 'root-2027-v1',
                purpose,
                notBefore: input.certNotBefore,
                notAfter: input.certNotAfter,
                publicKeys: {
                  ed25519SpkiBase64: edPub.export({ type: 'spki', format: 'der' }).toString('base64'),
                  mldsa65SpkiBase64: dsaPub.export({ type: 'spki', format: 'der' }).toString('base64'),
                },
              };
              return { ...u, signatures: signDoc('minnex.signing-cert/1', u, rootEdPriv, rootDsaPriv) };
            }

            const signingCert = makeCert(input.feedKeyId, input.feedCertPurpose, relEd.publicKey, relDsa.publicKey);
            const tsSigningCert = makeCert(input.tsKeyId, input.tsCertPurpose, tsEd.publicKey, tsDsa.publicKey);

            let revocationsJson;
            if (input.existingRevocationsJson) {
              revocationsJson = input.existingRevocationsJson;
            } else {
              const revUnsigned = {
                format: 'minnex.key-revocation/1',
                issuerRootKeyId: 'root-2027-v1',
                sequence: input.revSequence,
                publishedAt: input.revPublishedAt,
                ...(input.revExpiresAt ? { expiresAt: input.revExpiresAt } : {}),
                revokedKeys: input.revokedEntries,
              };
              const revocations = {
                ...revUnsigned,
                signatures: signDoc('minnex.key-revocation/1', revUnsigned, rootEdPriv, rootDsaPriv),
              };
              revocationsJson = JSON.stringify(revocations);
            }
            const revBuf = Buffer.from(revocationsJson, 'utf8');

            const feedUnsigned = { ...input.feedBase, signingCert };
            const feed = {
              ...feedUnsigned,
              signatures: signDoc('minnex.update-feed/1', feedUnsigned, relEd.privateKey, relDsa.privateKey),
            };
            const feedJson = JSON.stringify(feed);
            const feedBuf = Buffer.from(feedJson, 'utf8');

            const tsUnsigned = {
              format: 'minnex.update-timestamp/1',
              app: input.feedBase.app,
              timestampSequence: input.timestampSequence,
              publishedAt: input.timestampPublishedAt,
              expiresAt: input.timestampExpiresAt,
              feed: {
                sequence: input.feedBase.feedSequence,
                sha256: crypto.createHash('sha256').update(feedBuf).digest('hex'),
                sizeBytes: feedBuf.length,
              },
              revocations: {
                sequence: input.revSequence,
                sha256: crypto.createHash('sha256').update(revBuf).digest('hex'),
                sizeBytes: revBuf.length,
              },
              signingCert: tsSigningCert,
            };
            const timestamp = {
              ...tsUnsigned,
              signatures: signDoc('minnex.update-timestamp/1', tsUnsigned, tsEd.privateKey, tsDsa.privateKey),
            };

            process.stdout.write(JSON.stringify({
              rootEdSpkiB64: rootEdPub.export({ type: 'spki', format: 'der' }).toString('base64'),
              rootDsaSpkiB64: rootDsaPub.export({ type: 'spki', format: 'der' }).toString('base64'),
              rootEdPrivatePem: rootEdPriv.export({ type: 'pkcs8', format: 'pem' }),
              rootDsaPrivatePem: rootDsaPriv.export({ type: 'pkcs8', format: 'pem' }),
              feedJson,
              revocationsJson,
              timestampJson: JSON.stringify(timestamp),
            }));
            """;

        var outJson = RunNodeScript(signerJs, inputJson);
        using var doc = JsonDocument.Parse(outJson);
        var root = doc.RootElement;
        var anchor = new ColdRootTrustAnchor(
            KeyId: "root-2027-v1",
            Ed25519SpkiBase64: root.GetProperty("rootEdSpkiB64").GetString()!,
            MlDsa65SpkiBase64: root.GetProperty("rootDsaSpkiB64").GetString()!,
            NotBefore: DateTimeOffset.Parse(rootNotBefore),
            NotAfter: DateTimeOffset.Parse(rootNotAfter),
            Provisioned: true);
        return new SignedTestBundle(
            anchor,
            root.GetProperty("feedJson").GetString()!,
            root.GetProperty("revocationsJson").GetString()!,
            root.GetProperty("timestampJson").GetString()!,
            root.GetProperty("rootEdPrivatePem").GetString()!,
            root.GetProperty("rootDsaPrivatePem").GetString()!);
    }

    static byte[] BuildTarGz(string topFolder, Dictionary<string, string> files)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var writer = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
        {
            foreach (var (relPath, content) in files)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, $"{topFolder}/{relPath}");
                var bytes = Encoding.UTF8.GetBytes(content);
                entry.DataStream = new MemoryStream(bytes);
                writer.WriteEntry(entry);
            }
        }
        return ms.ToArray();
    }

    static HttpClient CreateGatewayHttpsClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.None,
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }

    [Fact]
    public void Jcs_canonicalizer_matches_node24_rfc8785_bit_for_bit()
    {
        const string sample = """
            {
              "z": 1,
              "\uE000": "private-use",
              "\uD834\uDD1E": "treble-clef-surrogate-sorts-before-E000",
              "a": "line1\nline2\t\"quoted\"\\slash/\u0000\u001f",
              "nums": [-0.0, 0, 1e20, 1e21, 1e-6, 1e-7, 333333333.33333329, -1e-21, 42],
              "nested": { "b": true, "a": null, "c": false }
            }
            """;

        var csJcs = JcsCanonicalizer.CanonicalizeJson(sample);
        var nodeJcs = RunNodeScript("""
            const fs = require('node:fs');
            const obj = JSON.parse(fs.readFileSync(0, 'utf8'));
            function jcs(v) {
              if (v === null) return 'null';
              if (typeof v === 'boolean') return v ? 'true' : 'false';
              if (typeof v === 'number') return Object.is(v, -0) ? '0' : JSON.stringify(v);
              if (typeof v === 'string') return JSON.stringify(v);
              if (Array.isArray(v)) return '[' + v.map(jcs).join(',') + ']';
              const keys = Object.keys(v).sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
              return '{' + keys.map(k => JSON.stringify(k) + ':' + jcs(v[k])).join(',') + '}';
            }
            process.stdout.write(jcs(obj));
            """, sample);

        Assert.Equal(nodeJcs, csJcs);
    }

    [Fact]
    public void Dual_feed_verifier_enforces_ed25519_and_mldsa65_revocation_expiry_and_monotonic_sequence()
    {
        var rid = NodeUpdateEnvironment.DetectRid();
        var dummySha = Convert.ToHexStringLower(SHA256.HashData("binary"u8));
        var feedBase = new
        {
            format = "minnex.update-feed/1",
            app = "node",
            feedSequence = 5,
            publishedAt = "2027-02-01T12:00:00Z",
            revocationsUrl = "https://minnex.app/updates/revocations.json",
            channels = new
            {
                latest = new
                {
                    version = "0.9.4",
                    artifacts = new Dictionary<string, object>
                    {
                        [$"{rid}:standalone-tarball"] = new
                        {
                            filename = $"minnex-node-0.9.4-{rid}.tar.gz",
                            url = $"https://minnex.app/updates/node/download/0.9.4/minnex-node-0.9.4-{rid}.tar.gz",
                            sizeBytes = 6,
                            sha256 = dummySha,
                        },
                    },
                },
            },
            releases = new object[]
            {
                new
                {
                    format = "minnex.release-manifest/1",
                    app = "node",
                    version = "0.9.4",
                    channel = "latest",
                    releasedAt = "2027-02-01T12:00:00Z",
                    category = "security",
                    platforms = new[] { "all" },
                    summary = "Fix peer framing validation in the LAN gateway.",
                    security = new { scope = "node", advisoryId = "MINNEX-SA-2027-001", pauseSurfaceUntilUpdated = false },
                    wireProtocolVersion = 1,
                },
            },
        };

        var bundle = SignFeedWithNode24(feedBase, revSequence: 2);

        // Valid verification succeeds across BOTH ManagedFallback and (on macOS 26+) AppleCryptoKit!
        var managedOk = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(
            ExpectedApp: "node",
            TrustAnchors: [bundle.RootAnchor],
            RevocationsJson: bundle.RevocationsJson,
            MinFeedSequence: 5,
            MinRevocationSequence: 2,
            PqcBackend: PqcBackend.ManagedFallback,
            Now: DefaultTestNow));
        Assert.True(managedOk.Ok, managedOk.Reason);
        Assert.Equal("0.9.4", managedOk.Value!.Feed.Latest.Version);

        if (PqcProvider.IsAppleCryptoKitAvailable)
        {
            var appleOk = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(
                ExpectedApp: "node",
                TrustAnchors: [bundle.RootAnchor],
                RevocationsJson: bundle.RevocationsJson,
                PqcBackend: PqcBackend.AppleCryptoKit,
                Now: DefaultTestNow));
            Assert.True(appleOk.Ok, appleOk.Reason);
        }

        // Unprovisioned Cold Root slot fails closed.
        var unprovisionedAnchor = new ColdRootTrustAnchor(
            KeyId: "root-2027-v1",
            Ed25519SpkiBase64: "",
            MlDsa65SpkiBase64: "",
            NotBefore: DateTimeOffset.Parse("2027-01-01T00:00:00.000Z"),
            NotAfter: DateTimeOffset.Parse("2036-12-29T00:00:00.000Z"),
            Provisioned: false);
        var unprov = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(
            ExpectedApp: "node", TrustAnchors: [unprovisionedAnchor], Now: DefaultTestNow));
        Assert.False(unprov.Ok);
        Assert.Equal("unprovisioned_root_key", unprov.Code);

        // Compiled root-2027-v1 anchor rejects feeds signed by a different test root key.
        var wrongRoot = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(ExpectedApp: "node", Now: DefaultTestNow));
        Assert.False(wrongRoot.Ok);
        Assert.Equal("cert_ed25519_verification_failed", wrongRoot.Code);

        // Wrong expected app fails closed.
        var wrongApp = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(
            ExpectedApp: "photos", TrustAnchors: [bundle.RootAnchor], Now: DefaultTestNow));
        Assert.False(wrongApp.Ok);
        Assert.Equal("feed_app_mismatch", wrongApp.Code);

        // Feed sequence rollback fails closed.
        var rollbackFeed = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(
            ExpectedApp: "node", TrustAnchors: [bundle.RootAnchor], MinFeedSequence: 6, Now: DefaultTestNow));
        Assert.False(rollbackFeed.Ok);
        Assert.Equal("feed_sequence_rollback", rollbackFeed.Code);

        // Revocation sequence rollback fails closed.
        var rollbackRev = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(
            ExpectedApp: "node", TrustAnchors: [bundle.RootAnchor], RevocationsJson: bundle.RevocationsJson, MinRevocationSequence: 3, Now: DefaultTestNow));
        Assert.False(rollbackRev.Ok);
        Assert.Equal("revocation_sequence_rollback", rollbackRev.Code);

        // Tampering ONLY ed25519 signature (leaving mldsa65 intact) fails closed.
        var edTamperedObj = JsonNode.Parse(bundle.FeedJson)!.AsObject();
        var edBytes = Convert.FromBase64String(edTamperedObj["signatures"]!["ed25519"]!.GetValue<string>());
        edBytes[0] ^= 0xFF;
        edTamperedObj["signatures"]!["ed25519"] = Convert.ToBase64String(edBytes);
        var edRes = UpdateFeedVerifier.VerifyFeed(edTamperedObj.ToJsonString(), new VerifyFeedOptions(TrustAnchors: [bundle.RootAnchor], Now: DefaultTestNow));
        Assert.False(edRes.Ok);
        Assert.Equal("feed_ed25519_verification_failed", edRes.Code);

        // Tampering ONLY mldsa65 signature (leaving ed25519 intact) fails closed.
        var dsaTamperedObj = JsonNode.Parse(bundle.FeedJson)!.AsObject();
        var dsaBytes = Convert.FromBase64String(dsaTamperedObj["signatures"]!["mldsa65"]!.GetValue<string>());
        dsaBytes[12] ^= 0x01;
        dsaTamperedObj["signatures"]!["mldsa65"] = Convert.ToBase64String(dsaBytes);
        var dsaRes = UpdateFeedVerifier.VerifyFeed(dsaTamperedObj.ToJsonString(), new VerifyFeedOptions(TrustAnchors: [bundle.RootAnchor], Now: DefaultTestNow));
        Assert.False(dsaRes.Ok);
        Assert.Equal("feed_mldsa65_verification_failed", dsaRes.Code);

        // Revoked release key in signed revocations.json fails closed.
        var revokedBundle = SignFeedWithNode24(feedBase, revokedEntries:
        [
            new { keyId = "release-2027-v1", revokedAt = "2027-01-15T00:00:00Z", reason = "key_compromise" },
        ]);
        var revokedRes = UpdateFeedVerifier.VerifyFeed(revokedBundle.FeedJson, new VerifyFeedOptions(
            TrustAnchors: [revokedBundle.RootAnchor], RevocationsJson: revokedBundle.RevocationsJson, Now: DefaultTestNow));
        Assert.False(revokedRes.Ok);
        Assert.Equal("release_key_revoked", revokedRes.Code);

        // Expired signing certificate (publishedAt 2027-02-01 > notAfter 2027-01-20) fails closed.
        var expiredBundle = SignFeedWithNode24(feedBase, certNotBefore: "2027-01-01T00:00:00Z", certNotAfter: "2027-01-20T00:00:00Z");
        var expiredRes = UpdateFeedVerifier.VerifyFeed(expiredBundle.FeedJson, new VerifyFeedOptions(
            TrustAnchors: [expiredBundle.RootAnchor], Now: DefaultTestNow));
        Assert.False(expiredRes.Ok);
        Assert.Equal("cert_outside_validity_window", expiredRes.Code);

        // Expired signing certificate at wall-clock `now` (valid at publishedAt 2027-02-01, expired at now 2028-02-01) fails closed!
        var wallClockExpired = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(
            ExpectedApp: "node", TrustAnchors: [bundle.RootAnchor], Now: DateTimeOffset.Parse("2028-02-01T00:00:00Z")));
        Assert.False(wallClockExpired.Ok);
        Assert.Equal("cert_outside_validity_window", wallClockExpired.Code);

        // Feed signed with timestamp-purpose cert strictly fails with cert_wrong_purpose!
        var wrongPurposeBundle = SignFeedWithNode24(feedBase, feedKeyId: "timestamp-2027-v1", feedCertPurpose: "update-timestamp-signing");
        var wrongPurposeRes = UpdateFeedVerifier.VerifyFeed(wrongPurposeBundle.FeedJson, new VerifyFeedOptions(
            ExpectedApp: "node", TrustAnchors: [wrongPurposeBundle.RootAnchor], Now: DefaultTestNow));
        Assert.False(wrongPurposeRes.Ok);
        Assert.Equal("cert_wrong_purpose", wrongPurposeRes.Code);

        // Valid signed timestamp verifies cleanly with dedicated timestamp-2027-v1 cert.
        var tsOk = UpdateFeedVerifier.VerifyUpdateTimestamp(bundle.TimestampJson, new VerifyTimestampOptions(
            ExpectedApp: "node", TrustAnchors: [bundle.RootAnchor], MinTimestampSequence: 1, Now: DefaultTestNow));
        Assert.True(tsOk.Ok, tsOk.Reason);
        Assert.Equal(1, tsOk.Value!.TimestampSequence);

        // Expired signed timestamp fails closed with timestamp_expired.
        var tsExpired = UpdateFeedVerifier.VerifyUpdateTimestamp(bundle.TimestampJson, new VerifyTimestampOptions(
            ExpectedApp: "node", TrustAnchors: [bundle.RootAnchor], Now: DateTimeOffset.Parse("2027-02-10T00:00:00Z")));
        Assert.False(tsExpired.Ok);
        Assert.Equal("timestamp_expired", tsExpired.Code);

        // Optional expiresAt on update feed and key revocation list fail closed when expired.
        var expiringFeedBase = new Dictionary<string, object?>
        {
            ["format"] = "minnex.update-feed/1",
            ["app"] = "node",
            ["feedSequence"] = 5,
            ["publishedAt"] = "2027-02-01T12:00:00Z",
            ["expiresAt"] = "2027-02-15T12:00:00Z",
            ["revocationsUrl"] = "https://minnex.app/updates/revocations.json",
            ["channels"] = feedBase.channels,
            ["releases"] = feedBase.releases,
        };
        var expiringBundle = SignFeedWithNode24(expiringFeedBase, revSequence: 2, revExpiresAt: "2027-02-10T00:00:00Z");
        var expiringOk = UpdateFeedVerifier.VerifyFeed(expiringBundle.FeedJson, new VerifyFeedOptions(
            ExpectedApp: "node", TrustAnchors: [expiringBundle.RootAnchor], RevocationsJson: expiringBundle.RevocationsJson, Now: DefaultTestNow));
        Assert.True(expiringOk.Ok, expiringOk.Reason);
        var revExpired = UpdateFeedVerifier.VerifyRevocationList(expiringBundle.RevocationsJson, [expiringBundle.RootAnchor], now: DateTimeOffset.Parse("2027-02-11T00:00:00Z"));
        Assert.False(revExpired.Ok);
        Assert.Equal("revocation_expired", revExpired.Code);
        var feedExpired = UpdateFeedVerifier.VerifyFeed(expiringBundle.FeedJson, new VerifyFeedOptions(
            ExpectedApp: "node", TrustAnchors: [expiringBundle.RootAnchor], Now: DateTimeOffset.Parse("2027-02-16T00:00:00Z")));
        Assert.False(feedExpired.Ok);
        Assert.Equal("feed_expired", feedExpired.Code);

        // Timestamp with > 14-day validity window fails schema validation.
        var tooLongTsBundle = SignFeedWithNode24(feedBase, timestampPublishedAt: "2027-02-01T12:00:00Z", timestampExpiresAt: "2027-02-20T12:00:00Z");
        var tooLongTs = UpdateFeedVerifier.VerifyUpdateTimestamp(tooLongTsBundle.TimestampJson, new VerifyTimestampOptions(
            ExpectedApp: "node", TrustAnchors: [tooLongTsBundle.RootAnchor], Now: DefaultTestNow));
        Assert.False(tooLongTs.Ok);
        Assert.Equal("invalid_timestamp_schema", tooLongTs.Code);
    }

    [Fact]
    public void Five_category_urgency_resolver_enforces_precedence_sticky_migration_and_package_managers()
    {
        var dummySha = Convert.ToHexStringLower(SHA256.HashData("bin"u8));
        var feed = new UpdateFeedDocument(
            Format: UpdateFeedVerifier.UpdateFeedFormat,
            App: "node",
            FeedSequence: 10,
            PublishedAt: DateTimeOffset.Parse("2027-03-01T00:00:00Z"),
            RevocationsUrl: "https://minnex.app/updates/revocations.json",
            Latest: new FeedChannelHead("0.9.5", new Dictionary<string, FeedArtifactEntry>
            {
                ["linux-x64:standalone-tarball"] = new("minnex-node-0.9.5-linux-x64.tar.gz", "https://minnex.app/updates/node/download/0.9.5/minnex-node-0.9.5-linux-x64.tar.gz", 100, dummySha, null, null, null, null),
            }),
            Beta: null,
            Releases:
            [
                new ReleaseManifest("minnex.release-manifest/1", "node", "0.9.2", "latest", DateTimeOffset.Parse("2027-02-01T00:00:00Z"),
                    "silent", ["win-x64"], "Windows packaging cleanup only.", null, null, null, null, 1, null, null),
                new ReleaseManifest("minnex.release-manifest/1", "node", "0.9.3", "latest", DateTimeOffset.Parse("2027-02-10T00:00:00Z"),
                    "migration", ["all"], "Upgrades local node state schema.", null,
                    new ReleaseMigrationMeta(new Dictionary<string, int> { ["node.sqlite"] = 1 }, new Dictionary<string, int> { ["node.sqlite"] = 2 }, 15, "Adds index to node state.", false),
                    null, null, 1, null, null),
                new ReleaseManifest("minnex.release-manifest/1", "node", "0.9.4", "latest", DateTimeOffset.Parse("2027-02-20T00:00:00Z"),
                    "security", ["all"], "Fix gateway framing validation.",
                    new ReleaseSecurityMeta("node", "MINNEX-SA-2027-001", true), null, null, null, 1, null, null),
                new ReleaseManifest("minnex.release-manifest/1", "node", "0.9.5", "latest", DateTimeOffset.Parse("2027-03-01T00:00:00Z"),
                    "recommended", ["all"], "Improve GPU queue latency.", null, null, null, null, 1, null, null),
            ],
            SigningCert: new ReleaseSigningCert("minnex.signing-cert/1", "release-2027-v1", "root-2027-v1", "update-feed-signing",
                DateTimeOffset.Parse("2027-01-01T00:00:00Z"), DateTimeOffset.Parse("2027-12-31T00:00:00Z"),
                new HybridPublicKeys("", ""), new HybridSignatures("", "")),
            Signatures: new HybridSignatures("", ""));

        // 1. Sticky migration safety invariant: skipping both 0.9.3 (migration) and 0.9.4 (security) yields security rank 4
        //    AND keeps requiresMigrationSnapshot=true, requiresPrevBinaryRetention=true, autoInstallAllowed=false!
        var sticky = UpdateUrgencyResolver.Resolve(feed, new UpdateResolutionContext(
            InstalledVersion: "0.9.1",
            Channel: "latest",
            TargetRid: "linux-x64",
            InstallKind: "standalone-tarball",
            Capabilities: new NodeUpdateCapabilities(NetworkGatewayEnabled: true, OnlineEnabled: true, NodePairedOrListening: true)));
        Assert.Equal("update_available", sticky.Action);
        Assert.Equal("security", sticky.EffectiveCategory);
        Assert.Equal(4, sticky.Rank);
        Assert.True(sticky.RequiresMigrationSnapshot);
        Assert.True(sticky.RequiresPrevBinaryRetention);
        Assert.False(sticky.AutoInstallAllowed);
        Assert.True(sticky.PausePeerListenerUntilUpdated);
        Assert.Equal("MINNEX-SA-2027-001", sticky.AdvisoryId);
        Assert.True(sticky.CanSelfUpdate);

        // 2. OS package manager (.deb) classifies as manual with apt command and canSelfUpdate=false.
        var deb = UpdateUrgencyResolver.Resolve(feed, new UpdateResolutionContext(
            InstalledVersion: "0.9.4",
            Channel: "latest",
            TargetRid: "linux-x64",
            InstallKind: "deb",
            Capabilities: new NodeUpdateCapabilities(NodePairedOrListening: true)));
        Assert.Equal("manual", deb.EffectiveCategory);
        Assert.Equal(5, deb.Rank);
        Assert.False(deb.CanSelfUpdate);
        Assert.Equal("sudo apt update && sudo apt install --only-upgrade minnex-node", deb.ManualCommand);

        // 3. Inactive security scope downgrades security -> recommended (when only 0.9.4 applies).
        var inactiveSec = UpdateUrgencyResolver.Resolve(
            feed with { Latest = new FeedChannelHead("0.9.4", feed.Latest.Artifacts) },
            new UpdateResolutionContext(
                InstalledVersion: "0.9.3",
                Channel: "latest",
                TargetRid: "linux-x64",
                InstallKind: "standalone-tarball",
                Capabilities: new NodeUpdateCapabilities(NetworkGatewayEnabled: false, OnlineEnabled: false, NodePairedOrListening: false)));
        Assert.Equal("recommended", inactiveSec.EffectiveCategory);
        Assert.False(inactiveSec.PausePeerListenerUntilUpdated);

        // 4. Platform-excluded silent release stays silent (0.9.1 -> 0.9.2 on linux-x64).
        var silent = UpdateUrgencyResolver.Resolve(
            feed with { Latest = new FeedChannelHead("0.9.2", feed.Latest.Artifacts) },
            new UpdateResolutionContext(
                InstalledVersion: "0.9.1",
                Channel: "latest",
                TargetRid: "linux-x64",
                InstallKind: "standalone-tarball",
                Capabilities: new NodeUpdateCapabilities()));
        Assert.Equal("silent", silent.EffectiveCategory);
        Assert.Equal(1, silent.Rank);

        // 5. Rolled-back version is suppressed until strictly newer version ships.
        var suppressed = UpdateUrgencyResolver.Resolve(feed, new UpdateResolutionContext(
            InstalledVersion: "0.9.1",
            Channel: "latest",
            TargetRid: "linux-x64",
            InstallKind: "standalone-tarball",
            Capabilities: new NodeUpdateCapabilities(),
            RolledBackVersions: new Dictionary<string, RolledBackVersionRecord>
            {
                ["0.9.5"] = new("0.9.1", DateTimeOffset.Parse("2027-03-02T00:00:00Z"), "health_failed"),
            }));
        Assert.Equal("suppressed_rolled_back", suppressed.Action);
    }

    [Fact]
    public async Task Standalone_poller_admin_update_prev_swap_rollback_and_circuit_breaker_work_end_to_end()
    {
        await using var scratch = new Scratch();
        var rid = NodeUpdateEnvironment.DetectRid();

        // Build a valid .tar.gz update payload containing version 0.9.4.
        var goodArchive = BuildTarGz($"minnex-node-0.9.4-{rid}", new Dictionary<string, string>
        {
            ["version.txt"] = "0.9.4",
            ["minnex-node"] = "#!/bin/sh\necho 0.9.4\n",
        });
        var goodSha256 = Convert.ToHexStringLower(SHA256.HashData(goodArchive));
        var serveCorruptArchive = false;
        string? observedUserAgent = null;
        string currentFeedJson = "";
        string currentRevJson = "";
        string currentTsJson = "";

        // Spin up a loopback mock update edge server.
        var edgeBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        edgeBuilder.Configuration.Sources.Clear();
        edgeBuilder.Logging.ClearProviders();
        edgeBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var edgeApp = edgeBuilder.Build();
        edgeApp.MapGet("/updates/node/minnex-update.json", (HttpContext ctx) =>
        {
            observedUserAgent = ctx.Request.Headers.UserAgent.ToString();
            return Results.Text(currentFeedJson, "application/json");
        });
        edgeApp.MapGet("/updates/node/timestamp.json", () => Results.Text(currentTsJson, "application/json"));
        edgeApp.MapGet("/updates/revocations.json", () => Results.Text(currentRevJson, "application/json"));
        edgeApp.MapGet("/updates/node/download/0.9.4/archive.tar.gz", () =>
        {
            var bytes = serveCorruptArchive ? Encoding.UTF8.GetBytes("corrupted-bytes-mismatch") : goodArchive;
            return Results.Bytes(bytes, "application/gzip");
        });
        await edgeApp.StartAsync();
        var edgeBase = NodeTransports.ListenAddress(edgeApp).TrimEnd('/');

        // Sign a critical security node update with pauseSurfaceUntilUpdated = true!
        var signedBundle = SignFeedWithNode24(new
        {
            format = "minnex.update-feed/1",
            app = "node",
            feedSequence = 1,
            publishedAt = "2027-02-01T12:00:00Z",
            revocationsUrl = $"{edgeBase}/updates/revocations.json",
            channels = new
            {
                latest = new
                {
                    version = "0.9.4",
                    artifacts = new Dictionary<string, object>
                    {
                        [$"{rid}:standalone-tarball"] = new
                        {
                            filename = "archive.tar.gz",
                            url = $"{edgeBase}/updates/node/download/0.9.4/archive.tar.gz",
                            sizeBytes = goodArchive.Length,
                            sha256 = goodSha256,
                        },
                    },
                },
            },
            releases = new object[]
            {
                new
                {
                    format = "minnex.release-manifest/1",
                    app = "node",
                    version = "0.9.4",
                    channel = "latest",
                    releasedAt = "2027-02-01T12:00:00Z",
                    category = "security",
                    platforms = new[] { "all" },
                    summary = "Fix peer framing validation in the LAN gateway.",
                    security = new { scope = "node", advisoryId = "MINNEX-SA-2027-001", pauseSurfaceUntilUpdated = true },
                    wireProtocolVersion = 1,
                },
            },
        });
        currentFeedJson = signedBundle.FeedJson;
        currentRevJson = signedBundle.RevocationsJson;
        currentTsJson = signedBundle.TimestampJson;

        var settings = NodeSettings.Load(scratch.Paths.Data) with
        {
            Updates = new NodeUpdateSettings(Enabled: true, Channel: "latest", OfflineOnly: false),
        };
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(
            bindAddress: "127.0.0.1",
            acceptCompute: true,
            allowRemoteAdmin: true,
            sharedApps: ["photos"]);
        settings.Save(scratch.Paths.Data);

        var restartVerifier = new StubRestartVerifier(healthy: true);
        var updateEnv = new NodeUpdateEnvironment(
            InstalledVersion: "0.9.1",
            TargetRid: rid,
            InstallKind: "standalone-tarball",
            IsStandalone: true,
            InstallDirectory: scratch.InstallDir,
            FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
            TrustAnchors: [signedBundle.RootAnchor],
            AllowLoopbackHttpFeed: true);

        var transport = new LoopbackTokenTransport(scratch.Paths.State);
        var clock = new ManualTime(DefaultTestNow);
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            settings,
            time: clock,
            mdnsPacketSink: _ => { },
            tailscale: NoTailscale.Instance,
            defaultComputerName: () => "Standalone Node",
            updateEnvironment: updateEnv,
            updateRestartVerifier: restartVerifier,
            updateRandom01: () => 0.5);
        await host.StartAsync();

        var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
        var updater = host.Services.GetRequiredService<NodeUpdateService>();
        var gwPort = gateway.ListeningPort!.Value;

        // Verify 24h + [0, 30m] jitter calculation (0.5 -> 24h 15m).
        Assert.Equal(TimeSpan.FromHours(24) + TimeSpan.FromMinutes(15), updater.ComputeNextCheckDelay());

        // Trigger signed feed check and verify User-Agent + /v1/status DTO forwarding + circuit breaker activation!
        var check = await updater.CheckForUpdatesAsync();
        Assert.True(check.Ok, check.ErrorMessage);
        Assert.Equal($"Minnex.Node/0.9.1 ({rid}; standalone)", observedUserAgent);
        Assert.NotNull(updater.PeerListenerPause);
        Assert.Equal("0.9.4", updater.PeerListenerPause!.RequiredVersion);

        // Verify Minnex.Node.Client.NodeApi deserializes /v1/status updateStatus cleanly!
        var localEndpoint = transport.Started(host);
        using var nodeApi = new NodeApi(Minnex.Node.Client.NodeEndpoint.ForUrl(new Uri(localEndpoint.Url!), transport.Token));
        var clientStatus = await nodeApi.GetStatusAsync();
        Assert.NotNull(clientStatus.UpdateStatus);
        Assert.Equal("0.9.4", clientStatus.UpdateStatus!.AvailableVersion);
        Assert.Equal("0.9.1", clientStatus.UpdateStatus.InstalledVersion);
        Assert.Equal("security", clientStatus.UpdateStatus.Category);
        Assert.Equal("node", clientStatus.UpdateStatus.Scope);
        Assert.Equal("MINNEX-SA-2027-001", clientStatus.UpdateStatus.AdvisoryId);
        Assert.True(clientStatus.UpdateStatus.PausePeerListenerUntilUpdated);
        Assert.True(clientStatus.UpdateStatus.CanSelfUpdate);
        Assert.Equal("standalone-tarball", clientStatus.UpdateStatus.InstallKind);

        // Local loopback /health stays 100% operational while peer listener is paused!
        var localHealth = await nodeApi.GetHealthAsync();
        Assert.Equal("ok", localHealth.Status);

        // Provision paired devices with explicit scoped grants (admin+compute desktop, compute-only desktop, viewer browser).
        var (_, desktopToken) = gateway.StateStore.AddDevice(
            "Laptop",
            "desktop",
            approvedGrants:
            [
                TestStageOutputs.PhotosComputeGrant(),
                Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AdminUpdate(),
            ]);
        var (_, computeOnlyToken) = gateway.StateStore.AddDevice(
            "Gaming Desktop",
            "node",
            approvedGrants: [TestStageOutputs.PhotosComputeGrant()]);
        var (_, browserToken) = gateway.StateStore.AddDevice(
            "Phone Browser",
            "browser",
            approvedGrants: [Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppView("photos")]);

        using var gwClient = CreateGatewayHttpsClient();

        // Circuit breaker checks:
        // 1. Unauthenticated /pair/info is paused with 503 node_update_required.
        var pausedPairInfo = await gwClient.GetAsync($"https://127.0.0.1:{gwPort}/pair/info");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, pausedPairInfo.StatusCode);
        var pausedPairBody = await pausedPairInfo.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("node_update_required", (string?)pausedPairBody?["error"]?["code"]);
        Assert.Equal("0.9.4", (string?)pausedPairBody?["requiredVersion"]);
        Assert.Equal("MINNEX-SA-2027-001", (string?)pausedPairBody?["advisoryId"]);

        // 2. Gateway compute route (/node/v1/packs) and reverse proxy route (/photos/api/ping) return 503 node_update_required!
        using (var packsReq = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{gwPort}/node/v1/packs"))
        {
            packsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
            var packsResp = await gwClient.SendAsync(packsReq);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, packsResp.StatusCode);
            var body = await packsResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("node_update_required", (string?)body?["error"]?["code"]);
        }
        using (var proxyReq = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{gwPort}/photos/api/ping"))
        {
            proxyReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
            var proxyResp = await gwClient.SendAsync(proxyReq);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, proxyResp.StatusCode);
            var body = await proxyResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("node_update_required", (string?)body?["error"]?["code"]);
        }

        // 3. Authenticated /node/health and /node/v1/status stay alive while paused!
        using (var healthReq = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{gwPort}/node/health"))
        {
            healthReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
            var healthResp = await gwClient.SendAsync(healthReq);
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
        }
        using (var statusReq = new HttpRequestMessage(HttpMethod.Get, $"https://127.0.0.1:{gwPort}/node/v1/status"))
        {
            statusReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
            var statusResp = await gwClient.SendAsync(statusReq);
            Assert.Equal(HttpStatusCode.OK, statusResp.StatusCode);
            var statusObj = await statusResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("0.9.4", (string?)statusObj?["updateStatus"]?["availableVersion"]);
            Assert.True((bool?)statusObj?["updateStatus"]?["pausePeerListenerUntilUpdated"]);
        }

        // 4. POST /node/v1/admin/update rejects browser viewer token (403 device_scope_forbidden) AND compute-only token (403 grant_missing)!
        using (var browserReq = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{gwPort}/node/v1/admin/update"))
        {
            browserReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", browserToken);
            browserReq.Content = JsonContent.Create(new { targetVersion = "0.9.4" });
            var browserResp = await gwClient.SendAsync(browserReq);
            Assert.Equal(HttpStatusCode.Forbidden, browserResp.StatusCode);
            var body = await browserResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("device_scope_forbidden", (string?)body?["error"]?["code"]);
        }

        using (var computeOnlyReq = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{gwPort}/node/v1/admin/update"))
        {
            computeOnlyReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", computeOnlyToken);
            computeOnlyReq.Content = JsonContent.Create(new { targetVersion = "0.9.4" });
            var computeOnlyResp = await gwClient.SendAsync(computeOnlyReq);
            Assert.Equal(HttpStatusCode.Forbidden, computeOnlyResp.StatusCode);
            var body = await computeOnlyResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("grant_missing", (string?)body?["error"]?["code"]);
        }

        // 4b. Disabling allowRemoteAdmin blocks even an admin:update-granted desktop token with 403 admin_remote_disabled!
        await gateway.UpdatePolicyAsync(gateway.CurrentPolicy with
        {
            Capabilities = gateway.CurrentPolicy.Capabilities with
            {
                AllowRemoteAdmin = new Tjalve.Minnex.Storage.Security.AllowRemoteAdminCapability(false),
            },
        });
        using (var disabledAdminReq = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{gwPort}/node/v1/admin/update"))
        {
            disabledAdminReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
            disabledAdminReq.Content = JsonContent.Create(new { targetVersion = "0.9.4" });
            var disabledAdminResp = await gwClient.SendAsync(disabledAdminReq);
            Assert.Equal(HttpStatusCode.Forbidden, disabledAdminResp.StatusCode);
            var body = await disabledAdminResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("admin_remote_disabled", (string?)body?["error"]?["code"]);
        }
        await gateway.UpdatePolicyAsync(gateway.CurrentPolicy with
        {
            Capabilities = gateway.CurrentPolicy.Capabilities with
            {
                AllowRemoteAdmin = new Tjalve.Minnex.Storage.Security.AllowRemoteAdminCapability(true),
            },
        });

        // 5. POST /node/v1/admin/update rejects client-supplied URLs (zero client trust -> 400 invalid_input)!
        using (var evilUrlReq = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{gwPort}/node/v1/admin/update"))
        {
            evilUrlReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
            evilUrlReq.Content = JsonContent.Create(new { targetVersion = "0.9.4", url = "https://evil.example/payload.tar.gz" });
            var evilResp = await gwClient.SendAsync(evilUrlReq);
            Assert.Equal(HttpStatusCode.BadRequest, evilResp.StatusCode);
        }

        // 6. Corrupt archive SHA-256 mismatch fails cleanly (502) and leaves InstallDir untouched!
        serveCorruptArchive = true;
        using (var corruptReq = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{gwPort}/node/v1/admin/update"))
        {
            corruptReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
            corruptReq.Content = JsonContent.Create(new { targetVersion = "0.9.4" });
            var corruptResp = await gwClient.SendAsync(corruptReq);
            Assert.Equal(HttpStatusCode.BadGateway, corruptResp.StatusCode);
            Assert.Equal("0.9.1", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        }

        // 7. Valid desktop POST /node/v1/admin/update succeeds even while peer listener is paused:
        //    verifies feed + archive SHA-256, drains, retains .prev, and atomically swaps!
        serveCorruptArchive = false;
        using (var updateReq = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{gwPort}/node/v1/admin/update"))
        {
            updateReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
            updateReq.Content = JsonContent.Create(new { targetVersion = "0.9.4" });
            var updateResp = await gwClient.SendAsync(updateReq);
            Assert.Equal(HttpStatusCode.Accepted, updateResp.StatusCode);
            var updateObj = await updateResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("updating", (string?)updateObj?["status"]);
            Assert.True((bool?)updateObj?["drained"]);
            Assert.True((bool?)updateObj?["swapped"]);
        }

        Assert.Equal(1, restartVerifier.CallCount);
        Assert.Equal("0.9.4", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        Assert.Equal("0.9.1", File.ReadAllText(Path.Combine(scratch.InstallDir + ".prev", "version.txt")));

        await host.StopAsync();
        await edgeApp.StopAsync();
    }

    [Fact]
    public async Task Admin_update_returns_manual_command_for_deb_and_reverts_prev_on_health_failure()
    {
        await using var scratch = new Scratch();
        var rid = NodeUpdateEnvironment.DetectRid();
        var goodArchive = BuildTarGz($"minnex-node-0.9.4-{rid}", new Dictionary<string, string>
        {
            ["version.txt"] = "0.9.4",
        });
        var goodSha256 = Convert.ToHexStringLower(SHA256.HashData(goodArchive));
        string feedJson = "";
        string revJson = "";
        string tsJson = "";

        var edgeBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        edgeBuilder.Configuration.Sources.Clear();
        edgeBuilder.Logging.ClearProviders();
        edgeBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var edgeApp = edgeBuilder.Build();
        edgeApp.MapGet("/updates/node/minnex-update.json", () => Results.Text(feedJson, "application/json"));
        edgeApp.MapGet("/updates/node/timestamp.json", () => Results.Text(tsJson, "application/json"));
        edgeApp.MapGet("/updates/revocations.json", () => Results.Text(revJson, "application/json"));
        edgeApp.MapGet("/updates/node/download/0.9.4/archive.tar.gz", () => Results.Bytes(goodArchive, "application/gzip"));
        await edgeApp.StartAsync();
        var edgeBase = NodeTransports.ListenAddress(edgeApp).TrimEnd('/');

        var bundle = SignFeedWithNode24(new
        {
            format = "minnex.update-feed/1",
            app = "node",
            feedSequence = 1,
            publishedAt = "2027-02-01T12:00:00Z",
            revocationsUrl = $"{edgeBase}/updates/revocations.json",
            channels = new
            {
                latest = new
                {
                    version = "0.9.4",
                    artifacts = new Dictionary<string, object>
                    {
                        [$"{rid}:standalone-tarball"] = new
                        {
                            filename = "archive.tar.gz",
                            url = $"{edgeBase}/updates/node/download/0.9.4/archive.tar.gz",
                            sizeBytes = goodArchive.Length,
                            sha256 = goodSha256,
                        },
                    },
                },
            },
            releases = new object[]
            {
                new
                {
                    format = "minnex.release-manifest/1",
                    app = "node",
                    version = "0.9.4",
                    channel = "latest",
                    releasedAt = "2027-02-01T12:00:00Z",
                    category = "recommended",
                    platforms = new[] { "all" },
                    summary = "General performance and stability update.",
                    wireProtocolVersion = 1,
                },
            },
        });
        feedJson = bundle.FeedJson;
        revJson = bundle.RevocationsJson;
        tsJson = bundle.TimestampJson;

        var clock = new ManualTime(DefaultTestNow);
        var settings = NodeSettings.Load(scratch.Paths.Data);
        var tracker = new IdleTracker(clock);
        var drain = new NodeDrain(clock, tracker, () => { });

        // 1. OS package install (deb) refuses self-update cleanly and exposes exact apt manualCommand.
        using (var debUpdater = new NodeUpdateService(
            scratch.Paths, settings, drain, tracker,
            new NodeUpdateEnvironment("0.9.1", rid, "deb", true, scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [bundle.RootAnchor], AllowLoopbackHttpFeed: true),
            time: clock))
        {
            var res = await debUpdater.ApplyRemoteUpdateAsync("0.9.4");
            Assert.Equal(409, res.HttpStatus);
            Assert.Equal("manual_required", res.Status);
            Assert.False(res.CanSelfUpdate);
            Assert.Equal("sudo apt update && sudo apt install --only-upgrade minnex-node", res.ManualCommand);
        }

        // 2. Failing post-swap /health verification reverts InstallDir from .prev and records rolledBackVersion!
        var failingVerifier = new StubRestartVerifier(healthy: false);
        using (var tarballUpdater = new NodeUpdateService(
            scratch.Paths, settings, drain, tracker,
            new NodeUpdateEnvironment("0.9.1", rid, "standalone-tarball", true, scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [bundle.RootAnchor], AllowLoopbackHttpFeed: true),
            time: clock,
            restartVerifier: failingVerifier))
        {
            var res = await tarballUpdater.ApplyRemoteUpdateAsync("0.9.4");
            Assert.Equal(500, res.HttpStatus);
            Assert.Equal("rolled_back", res.Status);
            Assert.True(res.RolledBack);
            Assert.Equal("0.9.1", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));

            // Subsequent check suppresses the rolled-back 0.9.4 version automatically.
            var recheck = await tarballUpdater.CheckForUpdatesAsync();
            Assert.True(recheck.Ok);
            Assert.Equal("suppressed_rolled_back", recheck.Plan!.Action);
        }

        // 3. Disabling updates or enabling offlineOnly stops polling completely.
        var disabledSettings = settings with { Updates = new NodeUpdateSettings(Enabled: false) };
        using (var offUpdater = new NodeUpdateService(
            scratch.Paths, disabledSettings, drain, tracker,
            new NodeUpdateEnvironment("0.9.1", rid, "standalone-tarball", true, scratch.InstallDir)))
        {
            Assert.False(offUpdater.IsPollingEnabled);
        }

        var offlineSettings = settings with { Updates = new NodeUpdateSettings(Enabled: true, OfflineOnly: true) };
        using (var offlineUpdater = new NodeUpdateService(
            scratch.Paths, offlineSettings, drain, tracker,
            new NodeUpdateEnvironment("0.9.1", rid, "standalone-tarball", true, scratch.InstallDir)))
        {
            Assert.False(offlineUpdater.IsPollingEnabled);
        }

        await edgeApp.StopAsync();
    }

    [Fact]
    public async Task Archive_path_traversal_and_symlink_entries_are_rejected_before_swap()
    {
        await using var scratch = new Scratch();
        var rid = NodeUpdateEnvironment.DetectRid();

        // Build a malicious .tar.gz with a path-traversal entry and another with a symlink entry.
        byte[] traversalArchive;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            using (var writer = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, "../evil.txt")
                {
                    DataStream = new MemoryStream(Encoding.UTF8.GetBytes("pwn")),
                };
                writer.WriteEntry(entry);
            }
            traversalArchive = ms.ToArray();
        }

        byte[] symlinkArchive;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            using (var writer = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true))
            {
                var link = new PaxTarEntry(TarEntryType.SymbolicLink, "node/link")
                {
                    LinkName = "/etc/passwd",
                };
                writer.WriteEntry(link);
            }
            symlinkArchive = ms.ToArray();
        }

        byte[] activeArchive = traversalArchive;
        string feedJson = "";
        string revJson = "";
        string tsJson = "";

        var edgeBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        edgeBuilder.Configuration.Sources.Clear();
        edgeBuilder.Logging.ClearProviders();
        edgeBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var edgeApp = edgeBuilder.Build();
        edgeApp.MapGet("/updates/node/minnex-update.json", () => Results.Text(feedJson, "application/json"));
        edgeApp.MapGet("/updates/node/timestamp.json", () => Results.Text(tsJson, "application/json"));
        edgeApp.MapGet("/updates/revocations.json", () => Results.Text(revJson, "application/json"));
        edgeApp.MapGet("/updates/node/download/0.9.4/archive.tar.gz", () => Results.Bytes(activeArchive, "application/gzip"));
        await edgeApp.StartAsync();
        var edgeBase = NodeTransports.ListenAddress(edgeApp).TrimEnd('/');

        SignedTestBundle MakeSigned(byte[] payload, int seq, string? rootEdPem = null, string? rootDsaPem = null) => SignFeedWithNode24(new
        {
            format = "minnex.update-feed/1",
            app = "node",
            feedSequence = seq,
            publishedAt = "2027-02-01T12:00:00Z",
            revocationsUrl = $"{edgeBase}/updates/revocations.json",
            channels = new
            {
                latest = new
                {
                    version = "0.9.4",
                    artifacts = new Dictionary<string, object>
                    {
                        [$"{rid}:standalone-tarball"] = new
                        {
                            filename = "archive.tar.gz",
                            url = $"{edgeBase}/updates/node/download/0.9.4/archive.tar.gz",
                            sizeBytes = payload.Length,
                            sha256 = Convert.ToHexStringLower(SHA256.HashData(payload)),
                        },
                    },
                },
            },
            releases = new object[]
            {
                new
                {
                    format = "minnex.release-manifest/1",
                    app = "node",
                    version = "0.9.4",
                    channel = "latest",
                    releasedAt = "2027-02-01T12:00:00Z",
                    category = "recommended",
                    platforms = new[] { "all" },
                    summary = "Update archive safety check.",
                    wireProtocolVersion = 1,
                },
            },
        }, revSequence: seq, timestampSequence: seq, existingRootEdPrivatePem: rootEdPem, existingRootDsaPrivatePem: rootDsaPem);

        var clock = new ManualTime(DefaultTestNow);
        var settings = NodeSettings.Load(scratch.Paths.Data);
        var tracker = new IdleTracker(clock);
        var drain = new NodeDrain(clock, tracker, () => { });

        // 1. Path traversal rejected.
        var b1 = MakeSigned(traversalArchive, 1);
        feedJson = b1.FeedJson;
        revJson = b1.RevocationsJson;
        tsJson = b1.TimestampJson;
        using (var u1 = new NodeUpdateService(
            scratch.Paths, settings, drain, tracker,
            new NodeUpdateEnvironment("0.9.1", rid, "standalone-tarball", true, scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [b1.RootAnchor], AllowLoopbackHttpFeed: true),
            time: clock))
        {
            var r1 = await u1.ApplyRemoteUpdateAsync("0.9.4");
            Assert.Equal(502, r1.HttpStatus);
            Assert.Equal("archive_path_traversal", r1.Code);
            Assert.Equal("0.9.1", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        }

        // 2. Symlink entry rejected.
        activeArchive = symlinkArchive;
        var b2 = MakeSigned(symlinkArchive, 2, b1.RootEdPrivatePem, b1.RootDsaPrivatePem);
        feedJson = b2.FeedJson;
        revJson = b2.RevocationsJson;
        tsJson = b2.TimestampJson;
        using (var u2 = new NodeUpdateService(
            scratch.Paths, settings, drain, tracker,
            new NodeUpdateEnvironment("0.9.1", rid, "standalone-tarball", true, scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [b2.RootAnchor], AllowLoopbackHttpFeed: true),
            time: clock))
        {
            var r2 = await u2.ApplyRemoteUpdateAsync("0.9.4");
            Assert.Equal(502, r2.HttpStatus);
            Assert.Equal("archive_symlink_rejected", r2.Code);
            Assert.Equal("0.9.1", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        }

        await edgeApp.StopAsync();
    }

    [Fact]
    public void Committed_storage_contract_matches_embedded_resource_and_schema()
    {
        var embedded = NodeMigrationHook.LoadEmbeddedContract();
        Assert.Equal(StorageContract.FormatName, embedded.Format);
        Assert.Equal("node", embedded.App);
        Assert.True(embedded.DataSchemaVersion >= 1);
        Assert.Contains("settings.json", embedded.BackupGlobs);
        Assert.Contains("acceptances.json", embedded.BackupGlobs);
        Assert.Contains(".backups/**", embedded.ExcludeGlobs);

        // Locate repository root storage-contract.json from test output directory and verify exact parity.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoContractPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, StorageContract.FileName);
            if (File.Exists(candidate) && File.Exists(Path.Combine(dir.FullName, "minnex.node.slnx")))
            {
                repoContractPath = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(repoContractPath);
        var disk = StorageContract.Read(repoContractPath!);
        Assert.Equal(disk.ToJsonString(), embedded.ToJsonString());
    }

    [Fact]
    public async Task Admin_update_creates_migration_snapshot_on_migration_category_and_aborts_on_snapshot_failure()
    {
        await using var scratch = new Scratch();
        var rid = NodeUpdateEnvironment.DetectRid();
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.Save(scratch.Paths.Data);
        var acceptances = new Acceptances(scratch.Paths.Data);
        acceptances.Add("minnex-face", "1.0.0", new string('a', 64), "photos", DateTime.UtcNow);

        var archive = BuildTarGz($"minnex-node-0.9.5-{rid}", new Dictionary<string, string>
        {
            ["version.txt"] = "0.9.5",
        });
        var archiveSha256 = Convert.ToHexStringLower(SHA256.HashData(archive));
        string feedJson = "";
        string revJson = "";
        string tsJson = "";

        var edgeBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        edgeBuilder.Configuration.Sources.Clear();
        edgeBuilder.Logging.ClearProviders();
        edgeBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var edgeApp = edgeBuilder.Build();
        edgeApp.MapGet("/updates/node/minnex-update.json", () => Results.Text(feedJson, "application/json"));
        edgeApp.MapGet("/updates/node/timestamp.json", () => Results.Text(tsJson, "application/json"));
        edgeApp.MapGet("/updates/revocations.json", () => Results.Text(revJson, "application/json"));
        edgeApp.MapGet("/updates/node/download/0.9.5/archive.tar.gz", () => Results.Bytes(archive, "application/gzip"));
        await edgeApp.StartAsync();
        var edgeBase = NodeTransports.ListenAddress(edgeApp).TrimEnd('/');

        var bundle = SignFeedWithNode24(new
        {
            format = "minnex.update-feed/1",
            app = "node",
            feedSequence = 1,
            publishedAt = "2027-02-01T12:00:00Z",
            revocationsUrl = $"{edgeBase}/updates/revocations.json",
            channels = new
            {
                latest = new
                {
                    version = "0.9.5",
                    artifacts = new Dictionary<string, object>
                    {
                        [$"{rid}:standalone-tarball"] = new
                        {
                            filename = "archive.tar.gz",
                            url = $"{edgeBase}/updates/node/download/0.9.5/archive.tar.gz",
                            sizeBytes = archive.Length,
                            sha256 = archiveSha256,
                        },
                    },
                },
            },
            releases = new object[]
            {
                new
                {
                    format = "minnex.release-manifest/1",
                    app = "node",
                    version = "0.9.5",
                    channel = "latest",
                    releasedAt = "2027-02-01T12:00:00Z",
                    category = "migration",
                    platforms = new[] { "all" },
                    summary = "Update node settings schema with automatic backup.",
                    wireProtocolVersion = 1,
                    migration = new
                    {
                        fromSchemaVersions = new Dictionary<string, int> { ["dataSchemaVersion"] = 1 },
                        toSchemaVersions = new Dictionary<string, int> { ["dataSchemaVersion"] = 2 },
                        estimatedDurationSeconds = 2,
                        description = "Back up node settings before upgrading.",
                        downgradeSupported = false,
                    },
                },
            },
        });
        feedJson = bundle.FeedJson;
        revJson = bundle.RevocationsJson;
        tsJson = bundle.TimestampJson;

        var clock = new ManualTime(DefaultTestNow);
        var tracker = new IdleTracker(clock);
        var drain = new NodeDrain(clock, tracker, () => { });
        var verifier = new StubRestartVerifier(healthy: true);

        // 1. Failing pre-update snapshot (simulated disk full via non-CoW 0 free bytes) aborts before swapping binary.
        using (var enospcUpdater = new NodeUpdateService(
            scratch.Paths, settings, drain, tracker,
            new NodeUpdateEnvironment("0.9.1", rid, "standalone-tarball", true, scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [bundle.RootAnchor], AllowLoopbackHttpFeed: true,
                MigrationFsOps: new MigrationFsOps
                {
                    ProbeCow = _ => new CowProbeResult(false, CowReflinkStrategy.None),
                    GetAvailableFreeBytes = _ => 1024,
                }),
            time: clock,
            restartVerifier: verifier))
        {
            var enospcRes = await enospcUpdater.ApplyRemoteUpdateAsync("0.9.5");
            Assert.Equal(507, enospcRes.HttpStatus);
            Assert.Equal("migration_insufficient_disk_space", enospcRes.Code);
            Assert.False(enospcRes.Swapped);
            Assert.Equal("0.9.1", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
            Assert.Equal(0, verifier.CallCount);
        }

        // 2. Successful migration update snapshots ~/Minnex/Node (settings.json + acceptances.json) before binary swap.
        using (var okUpdater = new NodeUpdateService(
            scratch.Paths, settings, drain, tracker,
            new NodeUpdateEnvironment("0.9.1", rid, "standalone-tarball", true, scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [bundle.RootAnchor], AllowLoopbackHttpFeed: true),
            time: clock,
            restartVerifier: verifier))
        {
            var okRes = await okUpdater.ApplyRemoteUpdateAsync("0.9.5");
            Assert.Equal(202, okRes.HttpStatus);
            Assert.Equal("updating", okRes.Status);
            Assert.True(okRes.Swapped);
            Assert.False(string.IsNullOrEmpty(okRes.MigrationSnapshotDir));
            Assert.True(Directory.Exists(okRes.MigrationSnapshotDir));

            var manifest = SnapshotManifest.Read(MigrationSnapshot.ManifestPath(okRes.MigrationSnapshotDir!));
            Assert.Equal("node", manifest.App);
            Assert.Equal("0.9.1", manifest.FromVersion);
            Assert.Equal("0.9.5", manifest.ToVersion);
            Assert.Contains(manifest.Files, f => f.RelativePath == "settings.json");
            Assert.Contains(manifest.Files, f => f.RelativePath == "acceptances.json");
            Assert.Equal("0.9.5", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        }

        await edgeApp.StopAsync();
    }

    [Fact]
    public async Task Startup_migration_hook_runs_guarded_migration_on_schema_bump_and_rolls_back_on_error()
    {
        await using var scratch = new Scratch();
        var settings = NodeSettings.Load(scratch.Paths.Data) with { IdleTimeoutSeconds = 420 };
        settings.Save(scratch.Paths.Data);
        var originalSettingsJson = File.ReadAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName));

        var v1Contract = NodeMigrationHook.LoadEmbeddedContract();

        // 1. Baseline startup at schema v1 records storage-schema.json without running a migration.
        var baseline = await NodeMigrationHook.RunStartupMigrationHookAsync(scratch.Paths, "0.9.1", v1Contract);
        Assert.Equal(MigrationRecoveryOutcome.None, baseline.RecoveryOutcome);
        Assert.False(baseline.MigrationRan);
        Assert.True(File.Exists(Path.Combine(scratch.Paths.State, NodeMigrationHook.SchemaStateFileName)));

        // 2. Schema increase (1 -> 2) with a failing migrator rolls back settings.json byte-for-byte.
        var v2Contract = v1Contract with { DataSchemaVersion = 2 };
        var failed = await NodeMigrationHook.RunStartupMigrationHookAsync(
            scratch.Paths,
            "0.9.5",
            v2Contract,
            migrateAsync: async (ctx, ct) =>
            {
                await File.WriteAllTextAsync(Path.Combine(ctx.DataDir, NodeSettings.FileName), "{\"corrupt\":true}", ct);
                throw new InvalidOperationException("Simulated schema v2 migration crash.");
            });
        Assert.True(failed.MigrationRan);
        Assert.Equal(GuardedMigrationOutcome.RolledBack, failed.MigrationOutcome);
        Assert.Equal(originalSettingsJson, File.ReadAllText(Path.Combine(scratch.Paths.Data, NodeSettings.FileName)));
        Assert.False(string.IsNullOrEmpty(failed.RollbackLogPath));
        Assert.True(File.Exists(failed.RollbackLogPath));

        // Acknowledge rolled-back journal so next startup can retry cleanly.
        Assert.True(MigrationSnapshot.AcknowledgeRolledBackMigration(scratch.Paths.State));

        // 3. Schema increase (1 -> 2) with a succeeding migrator commits and updates storage-schema.json to 2.
        var committed = await NodeMigrationHook.RunStartupMigrationHookAsync(
            scratch.Paths,
            "0.9.5",
            v2Contract,
            migrateAsync: (ctx, _) =>
            {
                var loaded = NodeSettings.Load(ctx.DataDir) with { IdleTimeoutSeconds = 900 };
                loaded.Save(ctx.DataDir);
                return Task.CompletedTask;
            });
        Assert.True(committed.MigrationRan);
        Assert.Equal(GuardedMigrationOutcome.Committed, committed.MigrationOutcome);
        Assert.False(string.IsNullOrEmpty(committed.SnapshotDir));
        Assert.Equal(900, NodeSettings.Load(scratch.Paths.Data).IdleTimeoutSeconds);

        // 4. Subsequent startup at schema v2 is a fast no-op.
        var steady = await NodeMigrationHook.RunStartupMigrationHookAsync(scratch.Paths, "0.9.5", v2Contract);
        Assert.False(steady.MigrationRan);
        Assert.Equal(2, steady.PreviousSchemaVersion);
        Assert.Equal(2, steady.TargetSchemaVersion);
    }

    [Fact]
    public void Compiled_root_2027_v1_anchor_verifies_phase0_signed_revocations_json()
    {
        var anchor = Assert.Single(UpdateTrustAnchors.CompiledColdRootKeys);
        Assert.Equal("root-2027-v1", anchor.KeyId);
        Assert.True(anchor.Provisioned);
        Assert.Equal(DateTimeOffset.Parse("2027-01-01T00:00:00.000Z"), anchor.NotBefore);
        Assert.Equal(DateTimeOffset.Parse("2036-12-29T00:00:00.000Z"), anchor.NotAfter);

        const string phase0RevocationsJson = """
            {
              "format": "minnex.key-revocation/1",
              "issuerRootKeyId": "root-2027-v1",
              "sequence": 1,
              "publishedAt": "2027-01-01T00:00:00.000Z",
              "revokedKeys": [],
              "signatures": {
                "ed25519": "Xje45eaEzqaEedU8mYv4VGoY2Om2Pj652fm/V9i8HQPUsxICas2NI1VBypANPeDjecMpFn6KwPDOq5vDuCroBw==",
                "mldsa65": "xsO2d/y3fn7+Sj72q9fdkGD+8eCRKaYmeoaFcwaDFqI3n9kpbLC1HCj1Y3t/LrmmIgzM4uq7yag0Xm7QMQfu7ZxQ6I0+kI8RtKwIyQdlemAli2bTlF+WzoTMC99oYKWpN3A5svEf3pmAPKK0SxO3PRGL+XjgJiFD/2Enz7cyrLvoFeY9W6Nst6nyz/6oTuqFsUmkK7W4BIQ7z0VJhF/2+uji0gTBwS7zCajg9DjTz488Rf+pVh7ygLN9frU0XnFt6g6aOkmE4rFc9c3AhElzee7ZRBAkKqaeybUFYd1JVy+FK/AGr/Skla0VwZamGRNeOjNtoj0GDAg13iHNIjvy3LWSEI0W6Vwk60bgAFbaZHN7hmaXj+Ywf5wLU0J6u2AoQglxnBVZwxv6h9iapntUP6dvIl25T/6eeXfuiv8SC+4DP2fHmn1ZrvSTw+auVCUmJSjnfFra9P6kouC/7kpYgQsbRnAaDPFwcE0UI1E2vhNiD+FB/wzRKiknTIrlXR4BnEEjq1mM+SmaUPvEOr9u99fPbT3ImqiILoeHJMChAgJ/WlNx9cFS+N23vH3BgXSpggL6bsFIw8POvtV1YMVom9W3wVu68T+xUqUEl1QWAzfSQu1I6awQsldQR/iBmCVz6Z87DGZwM5BXH/qWBDJsICO4IJJy75Wl0UplHK1bDhKHw/tZZ5sgyL1l6/hIP7EvVnKB1d99AG3h6V5ouvUM5bp6T6HWUzXZM6GOVFXt+OIc2R8sUYlJ2s1tXTuohEhDlU0M8gtDxzTETdFXU1PJV7wvunVsz7vIHanZM4UxA/Olh6IYFtODf8YtgTmt74XDqybjrK2LdXDlKSUzStJGJ6mxE0KSRPSqp23P06dIppX/CoFqQEjAihaV6dJtjyNG8AC3LXzswZaJ3Ud2wt67Z+hYyrclIx5idtTeZQCYUZNmSp0IQzrmTJKpvGTQBrI8MDHV86LQAy8Pcv4GXBBU96sI/kFgYaEeJyYMmZWzWBjJ2mACjkwdFa7BIx4KWafq5CxqnVSOTFhbdDyg4W1DK8AUZoqttyM5khd3J7XyOhlhg+ME8lOmHPir5qG8ooqfZux2ObdQBbPyRt/jst3WxdHU//VQ3GbhzSY1f6aBtSKWk9jojb0ZDHunGV1LFahcnOR09WFbsMOfmRtpBUaZ/ucrIp/RknTB42akY4f1h1HUtqFHFhT0sCM/Pe/UojMel4FVKmpSnjilr/KJo3a8KLUu692QUub90G+4cT8NIss1EAIUngvl7CoHm+NYZP4WH5yjfIFtVMZPUKJeF+l/4K2RpGPlrj8mMGI6GWsdU3E0sRdfJVBxdIQSRxk8p4PYh0Pz2a4H3He6kPPyuF3JQh0rDPz+2NLKhoTrL23Bc2wnwKz5YpZo9IdoaeMc/Ud2lqV1W+4Ryfex1yzwjLOmeQYxWoqUnjdG6ttPWozkAesc4yQz3n9l2go0gPXCn9D3sGovwJLLJ/jPpSYzUCbhGt1m9jzM4ynHaX+hytcTCAFkomkyYzNc8zpiS/XV02MgGPQhOWHH9JSQYEM8dDb2c4tI6G1on8AWA0k+4EvngYvI4HRB7WDhi4QpF8gPmRbK4bLUdIPuadi+6GahTSoPDcrAA+jWAJHBWC+TxQMYN6cbsd0MuaPJ2hbK6wvJv83QDWSDeTmaoot7xxQ/WMrF8gS79fx5lORvMyn4Lm9kRgnzK7j542N3X4ipHiTsO6xBhbwIot9PGxtBiSINoZpGC1i+GFGsBFxH82Z34TY7DqYaXFq9SRlxBdSDQ7pLksCt72v5nGqTQ6IimXpjdJ5PX2HO1o6ja3Xz0FdEXfQnBUH2bGW6C/v6SOXgdpJnf5EKlAOF/dovwNa5ByPpnlFJVQZ59LW2wc6ThCkzy5tAkW2DTE2srRNiNI0bgm6Ey8V5Bldbp9mj5CvXIdXBk4TQj5vzkr7ybJMmpgTaGYtUb5NPoJLtuCYhagYO81T0aAey4+6H68cdHwljUr4iCsILEajraHE/tz88Pg9vWAjpAV01FEMgClpsMBlyy5EQbWV1afHMcOHWxahVKiXV9MWvefrqsbDYG2tyl8ODqdymU5rT95J01YAriXYNbrDuzJaphTLYVXRUerHedbSxgaHhLJn3VTL9s9fkQF7+odeDDb3H5jFXRGn5NqgfGoOW2QpXuXwvcBvliJ5s3Mhb3i3yvqw+RUzmLckXVYwIavJ6V7yfrc8igCSUguqwuZ0JbyakUgktYee5OsCOj5f+7E5tb77g1LuLhF3xJIgrK5/eanq+sQVFlcnDItGF2mmq0rRj8Kw5HrQhJzweSedfzURrk3q5vEcwCDToGd/8EyfcURkDXmLmDMndxepfJ49ehF5miqfgS+7DrFWVA2zTaz8yev4TOlfA2DRaybq8Cwg3VxKXrziWO2vJ1feppRTnWETH5YgSVsPEBOs/+lX8PTeBNS2USNPsx9wGjdSQAPrNF5EHioT2CM2F3WHjTc4vXg1lHFRWOK64AaYfvGIIhsnM0yaZFVjONg2SN5segLPjld6HqCH3515/ylQJqtCTi2p826TS+PTrU794jq8+luhzIbgOXCwBzP+US2n/IymNv6R4vz6+UGhS8/283qCu5EKs8m0VAr5ObLDixLdjVRVynyBsQEdfQkbuq+nF+X9ScoiUXBgf+KtkAS0kh8FmlKiEOBodwfjewb0OBNFRk3E+hK35oRi6P2HzsHtuReSROh2itpD9lefLbfM0zsItXy8zAT44Np+IiiJBTs5fl23dXdFCcXf4vLXU29G2ss177/+8DBnMQFtflT4VGHVsuVq6vsmip9WxvCcj/FnKE2gjSqG5delaB30hbajVUD8PlPjmBmBJ3yvF2AAEp5sUcoIJCrwoxqINGNtGJxw8T1KzLdASXaHIDu8zl+QNmGMVYD6PMb+2NRfTZvh+SW2qHTVT2yK8YjSi0cLonvemD2nRHzaTmj9B3MV0Ntertc7xn8jQZB6gY/RNcEFyz44RfE70066D12pZwZ1ttqBgzur+iL6oNUjHjlmkncmfX7sxyY+U3+MzYGiozxve4MI+SN7oGqRTB5tRP3266Fq2KzOxooF2NY+MccqJrtERJM7sS7e+sCtop96iy7C8LKLMBZz0eHzR1xG3pVtxjstxmdabHkWVO3yN47nmVYUInJ/ZlLX+5NMxu4VcE1ia+4p6qAHgJBFkQLrdSCGypeGL1L2uWO5zEOi/9pSJ3xAhmelmXmyE0rsA+4pNxKcRl48DSQa6zSK93Yl29OhOdEb4lfwAWjUl2Dc7gOJOAlg6eTkIWsBQvbIQYj3ggHpILdG2+WMJVEEEXMxephWTaWevfXjsntzmXRg14jOj4lcswqnGFkkQ6VU0tM8XFqPH6Jk6ZDA4oi3590w7GWGchNYah0ntcEbQGwQdA11Jo3jP6iUL2v6Wgn/B/rXFAEvo3Be+lJuyh/3SYSOmA2C8RdzQrvQPbvyip1xGcPXZrhexlulkMITISPCQkJn8Gfgrf35I7j6/uucbxiVyBrRTLv6o9R051X8AWLbw/G347UbXgS46zYO6DKJ815ZXK5b7q7UmdwSjeQwdRC9RVk0ko2PNX7rOm1/uqlxCjn5S0Utd0JbeLevGH2k+70r4v/SLHpOJENdb5pdoqLo3XtKHDNtimqlCq2bSrtzZdrJLeYgYsdzg81m2id54C9ziFyMhF9IQQZ9I/GR9Ob/BRjEQCpO4ldEzLxuf97lC6336Go4rY7UtBSALd82Reu2qdYjZ2C8wi/4hIxkad9L0yWQVBk2KzhuDf4FlRX3+zsk3idkLRcPIB2L3ShuuggifvgMHnX1KHoGezdvW1xujq+xjinENc8VH3OHY7VWvvydhLO+fd6PXsu1Mn5UcCYaYbsPy9ec6NNfks/6q2i4+9ZJN9MTb5u5hTB1d461pCK1snsREpLKekznfHIgPaxmhsy8VtxcJXizb4EGYzWDeEG6nzaa7Dh63yp92P7fJqJHNNQfI1VwDw4ovqUNC2ebCRxJEZX+cs/iueBrumWl/3/pG2aDhe/GOJZI73y5qmR+rvf/hksuFnJLnaE9x0UxJ3dxCxCnymXiUN0NV39jGl6ykLFbHKhdAmOwPuj56/+A8935Oaz6MhNzaiVJPgH5VjBz40ROMnUKCMwx+IEl+6+lEABnnN8tcZK2rDerDeXHnfgSoMHAc9n4n06uRoKoh4RfNN+s9yeQHMTUljLN1DvB50Neg9PmnKid1ePoIDwZSm7yugg+wr7blDVmyttA0vEegVRMVmEymvj5YgZ1OpqC9+iW8mcErPeFYy4tCmHwQMLrwJkf1yDZjswMbdHqK9lSR0ggRG4aws8vc8vMMKVyZnqqywM8UPHeLjrzV7fYAAAAAAAAAAAAAAAAAAAAAAggLFR4n"
              }
            }
            """;

        var phase0Now = DateTimeOffset.Parse("2027-01-02T00:00:00.000Z");
        var managed = UpdateFeedVerifier.VerifyRevocationList(phase0RevocationsJson, minSequence: 1, pqcBackend: PqcBackend.ManagedFallback, now: phase0Now);
        Assert.True(managed.Ok, managed.Reason);
        Assert.Equal("root-2027-v1", managed.Value!.IssuerRootKeyId);
        Assert.Equal(1, managed.Value.Sequence);
        Assert.Empty(managed.Value.RevokedKeys);

        if (PqcProvider.IsAppleCryptoKitAvailable)
        {
            var apple = UpdateFeedVerifier.VerifyRevocationList(phase0RevocationsJson, minSequence: 1, pqcBackend: PqcBackend.AppleCryptoKit, now: phase0Now);
            Assert.True(apple.Ok, apple.Reason);
        }

        if (PqcProvider.IsDotNetMlDsaSupported)
        {
            var native = UpdateFeedVerifier.VerifyRevocationList(phase0RevocationsJson, minSequence: 1, pqcBackend: PqcBackend.DotNetNative, now: phase0Now);
            Assert.True(native.Ok, native.Reason);
        }

        // Negative tamper check: mutating sequence must fail both signatures against compiled root-2027-v1.
        var tampered = phase0RevocationsJson.Replace("\"sequence\": 1", "\"sequence\": 2", StringComparison.Ordinal);
        var bad = UpdateFeedVerifier.VerifyRevocationList(tampered, minSequence: 1, now: phase0Now);
        Assert.False(bad.Ok);
    }

    [Fact]
    public void Resolver_matches_all_five_pre_release_audit_conformance_vectors()
    {
        var dummyCert = new ReleaseSigningCert("minnex.signing-cert/1", "release-2027-v1", "root-2027-v1", "update-feed-signing",
            DateTimeOffset.Parse("2027-01-01T00:00:00Z"), DateTimeOffset.Parse("2027-12-31T00:00:00Z"),
            new HybridPublicKeys("", ""), new HybridSignatures("", ""));
        var dummySigs = new HybridSignatures("", "");

        UpdateFeedDocument MakeFeed(string latestVersion, ReleaseManifest[] releases, string? betaVersion = null) => new(
            Format: UpdateFeedVerifier.UpdateFeedFormat,
            App: "node",
            FeedSequence: 1,
            PublishedAt: DateTimeOffset.Parse("2027-02-01T00:00:00Z"),
            RevocationsUrl: "https://minnex.app/updates/revocations.json",
            Latest: new FeedChannelHead(latestVersion, new Dictionary<string, FeedArtifactEntry>()),
            Beta: betaVersion is not null ? new FeedChannelHead(betaVersion, new Dictionary<string, FeedArtifactEntry>()) : null,
            Releases: releases,
            SigningCert: dummyCert,
            Signatures: dummySigs);

        // Vector 1: manual_with_migration
        {
            var feed = MakeFeed("0.9.8",
            [
                new ReleaseManifest("minnex.release-manifest/1", "node", "0.9.8", "latest", DateTimeOffset.Parse("2027-02-01T00:00:00Z"),
                    "manual", ["all"], "Installer layout upgrade with library schema v2 migration.",
                    null,
                    new ReleaseMigrationMeta(new Dictionary<string, int> { ["library.db"] = 1 }, new Dictionary<string, int> { ["library.db"] = 2 }, 15, "Upgrades library index tables to schema v2.", false),
                    "0.9.8", "Please download the updated installer for the new runtime layout.", 2, null, null),
            ]);
            var plan = UpdateUrgencyResolver.Resolve(feed, new UpdateResolutionContext(
                "0.9.7", "latest", "win-x64", "nsis",
                new NodeUpdateCapabilities(NetworkGatewayEnabled: false, OnlineEnabled: true, NodePairedOrListening: false)));
            Assert.Equal("update_available", plan.Action);
            Assert.Equal("manual", plan.EffectiveCategory);
            Assert.True(plan.RequiresMigrationSnapshot);
            Assert.True(plan.RequiresPrevBinaryRetention);
            Assert.NotNull(plan.MigrationMeta);
            Assert.False(plan.AutoInstallAllowed);
            Assert.Empty(plan.PauseSurfaces ?? []);
        }

        // Vector 2 & 3: platform_specific_manual_boundary_on_linux & platform_specific_manual_boundary_on_windows
        {
            var feed = MakeFeed("0.9.9",
            [
                new ReleaseManifest("minnex.release-manifest/1", "node", "0.9.8", "latest", DateTimeOffset.Parse("2027-02-01T00:00:00Z"),
                    "manual", ["win-x64"], "Windows NSIS per-user folder migration.",
                    null, null, "0.9.8", "Windows installer migration required below 0.9.8.", 2, null, null),
                new ReleaseManifest("minnex.release-manifest/1", "node", "0.9.9", "latest", DateTimeOffset.Parse("2027-02-05T00:00:00Z"),
                    "recommended", ["all"], "Cross-platform search and reader improvements.",
                    null, null, null, null, 2, null, null),
            ]);

            var linuxPlan = UpdateUrgencyResolver.Resolve(feed, new UpdateResolutionContext(
                "0.9.7", "latest", "linux-x64", "appimage",
                new NodeUpdateCapabilities(NetworkGatewayEnabled: false, OnlineEnabled: true, NodePairedOrListening: false)));
            Assert.Equal("update_available", linuxPlan.Action);
            Assert.Equal("recommended", linuxPlan.EffectiveCategory);
            Assert.False(linuxPlan.RequiresMigrationSnapshot);
            Assert.True(linuxPlan.AutoInstallAllowed);
            Assert.Equal(["0.9.9"], linuxPlan.ApplicableReleases!.Select(r => r.Version).ToArray());
            Assert.Empty(linuxPlan.PauseSurfaces ?? []);

            var winPlan = UpdateUrgencyResolver.Resolve(feed, new UpdateResolutionContext(
                "0.9.7", "latest", "win-x64", "nsis",
                new NodeUpdateCapabilities(NetworkGatewayEnabled: false, OnlineEnabled: true, NodePairedOrListening: false)));
            Assert.Equal("update_available", winPlan.Action);
            Assert.Equal("manual", winPlan.EffectiveCategory);
            Assert.False(winPlan.RequiresMigrationSnapshot);
            Assert.False(winPlan.AutoInstallAllowed);
            Assert.Equal(["0.9.8", "0.9.9"], winPlan.ApplicableReleases!.Select(r => r.Version).ToArray());
            Assert.Empty(winPlan.PauseSurfaces ?? []);
        }

        // Vector 4: beta_migration_between_two_stables_on_latest_channel
        {
            var feed = MakeFeed("0.9.8",
            [
                new ReleaseManifest("minnex.release-manifest/1", "node", "0.9.8-beta.1", "beta", DateTimeOffset.Parse("2027-01-25T00:00:00Z"),
                    "migration", ["all"], "Experimental beta index schema trial.",
                    null,
                    new ReleaseMigrationMeta(new Dictionary<string, int> { ["study.db"] = 1 }, new Dictionary<string, int> { ["study.db"] = 2 }, 10, "Experimental beta table split.", false),
                    null, null, 2, null, null),
                new ReleaseManifest("minnex.release-manifest/1", "node", "0.9.8", "latest", DateTimeOffset.Parse("2027-02-01T00:00:00Z"),
                    "recommended", ["all"], "Stable release keeping schema v1.",
                    null, null, null, null, 2, null, null),
            ], betaVersion: "0.9.8-beta.1");

            var plan = UpdateUrgencyResolver.Resolve(feed, new UpdateResolutionContext(
                "0.9.7", "latest", "osx-arm64", "mac-zip",
                new NodeUpdateCapabilities(NetworkGatewayEnabled: false, OnlineEnabled: true, NodePairedOrListening: false)));
            Assert.Equal("update_available", plan.Action);
            Assert.Equal("recommended", plan.EffectiveCategory);
            Assert.False(plan.RequiresMigrationSnapshot);
            Assert.True(plan.AutoInstallAllowed);
            Assert.Equal(["0.9.8"], plan.ApplicableReleases!.Select(r => r.Version).ToArray());
            Assert.Empty(plan.PauseSurfaces ?? []);
        }

        // Vector 5: security_pause_survives_rolled_back_suppression
        {
            var feed = MakeFeed("0.9.8",
            [
                new ReleaseManifest("minnex.release-manifest/1", "node", "0.9.8", "latest", DateTimeOffset.Parse("2027-02-01T00:00:00Z"),
                    "security", ["all"], "Critical pairing transport hardening.",
                    new ReleaseSecurityMeta("node", "MINNEX-SA-2027-001", true),
                    null, null, null, 2, null, null),
            ]);

            var plan = UpdateUrgencyResolver.Resolve(feed, new UpdateResolutionContext(
                "0.9.7", "latest", "linux-x64", "standalone-tarball",
                new NodeUpdateCapabilities(NetworkGatewayEnabled: true, OnlineEnabled: true, NodePairedOrListening: true),
                RolledBackVersions: new Dictionary<string, RolledBackVersionRecord>
                {
                    ["0.9.8"] = new("0.9.7", DateTimeOffset.Parse("2027-01-02T00:00:00.000Z"), "Simulated post-update health check failure."),
                }));
            Assert.Equal("suppressed_rolled_back", plan.Action);
            Assert.Equal(["node"], plan.PauseSurfaces);
            Assert.True(plan.PausePeerListenerUntilUpdated);
            Assert.Equal("MINNEX-SA-2027-001", plan.AdvisoryId);
            Assert.Equal("0.9.8", plan.SecurityRequiredVersion);
        }
    }

    [Fact]
    public async Task Section3_pinned_revocations_immediate_persistence_freshness_redirects_equivocation_and_rotation()
    {
        await using var scratch = new Scratch();
        var rid = NodeUpdateEnvironment.DetectRid();
        var dummySha = Convert.ToHexStringLower(SHA256.HashData("bin"u8));

        string currentFeedJson = "";
        string currentRevJson = "";
        string currentTsJson = "";
        var revStatusCode = 200;
        var untrustedRevUrlHits = 0;
        string? redirectLocation = null;

        var edgeBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        edgeBuilder.Configuration.Sources.Clear();
        edgeBuilder.Logging.ClearProviders();
        edgeBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var edgeApp = edgeBuilder.Build();
        edgeApp.MapGet("/updates/node/minnex-update.json", () => Results.Text(currentFeedJson, "application/json"));
        edgeApp.MapGet("/updates/node/timestamp.json", () => Results.Text(currentTsJson, "application/json"));
        edgeApp.MapGet("/updates/revocations.json", (HttpContext ctx) =>
        {
            if (redirectLocation is not null)
            {
                ctx.Response.StatusCode = 302;
                ctx.Response.Headers.Location = redirectLocation;
                return Results.Empty;
            }
            if (revStatusCode != 200)
                return Results.StatusCode(revStatusCode);
            return Results.Text(currentRevJson, "application/json");
        });
        edgeApp.MapGet("/updates/revocations-redirected.json", () => Results.Text(currentRevJson, "application/json"));
        edgeApp.MapGet("/updates/redirect-loop", (HttpContext ctx) =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers.Location = "/updates/redirect-loop";
            return Results.Empty;
        });
        edgeApp.MapGet("/evil/revocations.json", () =>
        {
            untrustedRevUrlHits++;
            return Results.Text(currentRevJson, "application/json");
        });
        await edgeApp.StartAsync();
        var edgeBase = NodeTransports.ListenAddress(edgeApp).TrimEnd('/');

        object MakeFeedPayload(int seq, string version, string category = "recommended", object? security = null, string? revUrlInDoc = null, string? expiresAt = null)
        {
            var rel = new Dictionary<string, object?>
            {
                ["format"] = "minnex.release-manifest/1",
                ["app"] = "node",
                ["version"] = version,
                ["channel"] = "latest",
                ["releasedAt"] = "2027-02-01T12:00:00Z",
                ["category"] = category,
                ["platforms"] = new[] { "all" },
                ["summary"] = $"Release {version} trust freshness verification test.",
                ["wireProtocolVersion"] = 1,
            };
            if (security is not null) rel["security"] = security;

            var dict = new Dictionary<string, object?>
            {
                ["format"] = "minnex.update-feed/1",
                ["app"] = "node",
                ["feedSequence"] = seq,
                ["publishedAt"] = "2027-02-01T12:00:00Z",
                ["revocationsUrl"] = revUrlInDoc ?? $"{edgeBase}/evil/revocations.json",
                ["channels"] = new
                {
                    latest = new
                    {
                        version,
                        artifacts = new Dictionary<string, object>
                        {
                            [$"{rid}:standalone-tarball"] = new
                            {
                                filename = $"minnex-node-{version}-{rid}.tar.gz",
                                url = $"{edgeBase}/updates/node/download/{version}/archive.tar.gz",
                                sizeBytes = 3,
                                sha256 = dummySha,
                            },
                        },
                    },
                },
                ["releases"] = new object[] { rel },
            };
            if (expiresAt is not null) dict["expiresAt"] = expiresAt;
            return dict;
        }

        // 1. Clean profile: feed embeds an UNTRUSTED revocationsUrl (/evil/revocations.json),
        //    proving NodeUpdateService NEVER fetches revocationsUrl from remote feed JSON and uses pinned URL instead!
        var b1 = SignFeedWithNode24(
            MakeFeedPayload(seq: 1, version: "0.9.4", category: "security",
                security: new { scope = "node", advisoryId = "MINNEX-SA-2027-001", pauseSurfaceUntilUpdated = true }),
            revSequence: 1,
            timestampSequence: 1);
        currentFeedJson = b1.FeedJson;
        currentRevJson = b1.RevocationsJson;
        currentTsJson = b1.TimestampJson;

        var clock = new ManualTime(DefaultTestNow);
        var settings = NodeSettings.Load(scratch.Paths.Data);
        var tracker = new IdleTracker(clock);
        var drain = new NodeDrain(clock, tracker, () => { });

        NodeUpdateService MakeUpdater(string installedVersion = "0.9.1", NodeSettings? s = null) => new(
            scratch.Paths, s ?? settings, drain, tracker,
            new NodeUpdateEnvironment(installedVersion, rid, "standalone-tarball", true, scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                RevocationsUrl: $"{edgeBase}/updates/revocations.json",
                TimestampUrl: $"{edgeBase}/updates/node/timestamp.json",
                TrustAnchors: [b1.RootAnchor],
                AllowLoopbackHttpFeed: true),
            time: clock);

        using (var u = MakeUpdater())
        {
            var r1 = await u.CheckForUpdatesAsync();
            Assert.True(r1.Ok, r1.ErrorMessage);
            Assert.Equal(0, untrustedRevUrlHits);
            Assert.NotNull(u.PeerListenerPause);
            Assert.NotNull(u.ActiveSecurityPause);
            Assert.Equal("0.9.4", u.ActiveSecurityPause!.RequiredVersion);

            // 2. Same-host redirect succeeds cleanly.
            redirectLocation = $"{edgeBase}/updates/revocations-redirected.json";
            var sameHostRedir = await u.CheckForUpdatesAsync();
            Assert.True(sameHostRedir.Ok, sameHostRedir.ErrorMessage);

            // 3. Cross-host redirect is rejected!
            redirectLocation = "https://evil.example/revocations.json";
            var crossHost = await u.CheckForUpdatesAsync();
            Assert.False(crossHost.Ok);
            Assert.Equal("redirect_cross_host", crossHost.ErrorCode);

            // 3b. Exceeding 5 redirect hops is rejected!
            redirectLocation = $"{edgeBase}/updates/redirect-loop";
            var tooMany = await u.CheckForUpdatesAsync();
            Assert.False(tooMany.Ok);
            Assert.Equal("too_many_redirects", tooMany.ErrorCode);
            redirectLocation = null;

            // 3c. HTTPS -> HTTP protocol downgrade redirect is rejected!
            using (var downgradeHttp = new HttpClient(new StaticRedirectHandler("http://minnex.app/updates/revocations.json")))
            using (var httpsUpdater = new NodeUpdateService(
                scratch.Paths, settings, drain, tracker,
                new NodeUpdateEnvironment("0.9.1", rid, "standalone-tarball", true, scratch.InstallDir,
                    FeedUrl: UpdateTrustAnchors.DefaultNodeFeedUrl,
                    TrustAnchors: [b1.RootAnchor],
                    AllowLoopbackHttpFeed: false),
                time: clock,
                httpClient: downgradeHttp))
            {
                var downgrade = await httpsUpdater.CheckForUpdatesAsync();
                Assert.False(downgrade.Ok);
                Assert.Equal("redirect_protocol_downgrade", downgrade.ErrorCode);
            }

            // 4. Unavailable revocation ledger (HTTP 503) fails closed!
            revStatusCode = 503;
            var unavailable = await u.CheckForUpdatesAsync();
            Assert.False(unavailable.Ok);
            Assert.Equal("revocations_fetch_failed", unavailable.ErrorCode);
            revStatusCode = 200;

            // 5. Equivocation at same sequence (different revocations bytes at seq 1) fails closed!
            var equivRevBundle = SignFeedWithNode24(
                MakeFeedPayload(seq: 1, version: "0.9.4"),
                revSequence: 1,
                revExpiresAt: "2027-06-01T00:00:00Z",
                timestampSequence: 1,
                existingRootEdPrivatePem: b1.RootEdPrivatePem,
                existingRootDsaPrivatePem: b1.RootDsaPrivatePem);
            currentRevJson = equivRevBundle.RevocationsJson;
            currentTsJson = equivRevBundle.TimestampJson;
            currentFeedJson = equivRevBundle.FeedJson;
            var revEquiv = await u.CheckForUpdatesAsync();
            Assert.False(revEquiv.Ok);
            Assert.Equal("revocation_equivocation", revEquiv.ErrorCode);
            currentRevJson = b1.RevocationsJson;
            currentTsJson = b1.TimestampJson;
            currentFeedJson = b1.FeedJson;

            // 6. Stale / expired timestamp fails closed!
            clock.Advance(TimeSpan.FromDays(10)); // past 2027-02-08T12:00:00Z
            var staleTs = await u.CheckForUpdatesAsync();
            Assert.False(staleTs.Ok);
            Assert.Equal("timestamp_expired", staleTs.ErrorCode);
            // ActiveSecurityPause MUST survive failed feed refresh!
            Assert.NotNull(u.PeerListenerPause);
            clock.Advance(TimeSpan.FromDays(-10));
        }

        // 7. Offline restart & rollback suppression preserve ActiveSecurityPause on 0.9.1!
        NodeUpdateService.RecordRolledBackVersion(scratch.Paths.State, "0.9.4", "0.9.1", "health failed", clock.GetUtcNow());
        var offlineSettings = settings with { Updates = new NodeUpdateSettings(Enabled: true, OfflineOnly: true) };
        using (var offlineRestarted = MakeUpdater("0.9.1", offlineSettings))
        {
            // Hydrated immediately in constructor without ANY network call!
            Assert.NotNull(offlineRestarted.PeerListenerPause);
            Assert.Equal("0.9.4", offlineRestarted.PeerListenerPause!.RequiredVersion);
            Assert.Equal("MINNEX-SA-2027-001", offlineRestarted.PeerListenerPause.AdvisoryId);
        }

        // Even online check hitting suppressed_rolled_back keeps ActiveSecurityPause intact!
        using (var rolledBackUpdater = MakeUpdater("0.9.1"))
        {
            var supCheck = await rolledBackUpdater.CheckForUpdatesAsync();
            Assert.True(supCheck.Ok, supCheck.ErrorMessage);
            Assert.Equal("suppressed_rolled_back", supCheck.Plan!.Action);
            Assert.NotNull(rolledBackUpdater.PeerListenerPause);
            Assert.True(supCheck.Status!.PausePeerListenerUntilUpdated);
        }

        // 8. Revoked key in revocations seq 2 is IMMEDIATELY persisted BEFORE rejecting feed signed by revoked key!
        var revokedFeedBundle = SignFeedWithNode24(
            MakeFeedPayload(seq: 2, version: "0.9.5"),
            revokedEntries:
            [
                new { keyId = "release-2027-v1", revokedAt = "2027-02-01T10:00:00Z", reason = "key_compromise" },
            ],
            revSequence: 2,
            feedKeyId: "release-2027-v1", // signed by the newly revoked key!
            tsKeyId: "timestamp-2027-v2",
            timestampSequence: 2,
            existingRootEdPrivatePem: b1.RootEdPrivatePem,
            existingRootDsaPrivatePem: b1.RootDsaPrivatePem);
        currentRevJson = revokedFeedBundle.RevocationsJson;
        currentTsJson = revokedFeedBundle.TimestampJson;
        currentFeedJson = revokedFeedBundle.FeedJson;

        using (var revUpdater = MakeUpdater("0.9.1"))
        {
            var rejected = await revUpdater.CheckForUpdatesAsync();
            Assert.False(rejected.Ok);
            Assert.Equal("release_key_revoked", rejected.ErrorCode);
        }

        // Verify revocation survived on disk in node-updates.json despite rejected feed!
        var stateJson = JsonNode.Parse(File.ReadAllText(Path.Combine(scratch.Paths.State, NodeUpdateService.StateFileName)))!.AsObject();
        Assert.Equal(2, stateJson["lastRevocationSequence"]!.GetValue<int>());
        Assert.Contains("release-2027-v1", stateJson["cachedRevokedKeyIds"]!.AsArray().Select(n => n!.GetValue<string>()));

        // 9. Valid key rotation (release-2027-v2 + timestamp-2027-v2 under same root-2027-v1 reusing exact signed revocations seq 2) succeeds!
        var rotatedBundle = SignFeedWithNode24(
            MakeFeedPayload(seq: 2, version: "0.9.5", category: "recommended"),
            revSequence: 2,
            feedKeyId: "release-2027-v2",
            tsKeyId: "timestamp-2027-v2",
            timestampSequence: 2,
            existingRootEdPrivatePem: b1.RootEdPrivatePem,
            existingRootDsaPrivatePem: b1.RootDsaPrivatePem,
            existingRevocationsJson: revokedFeedBundle.RevocationsJson);
        currentRevJson = rotatedBundle.RevocationsJson;
        currentTsJson = rotatedBundle.TimestampJson;
        currentFeedJson = rotatedBundle.FeedJson;

        using (var rotUpdater = MakeUpdater("0.9.1"))
        {
            var rotRes = await rotUpdater.CheckForUpdatesAsync();
            Assert.True(rotRes.Ok, rotRes.ErrorMessage);
            Assert.Equal("0.9.5", rotRes.Plan!.TargetVersion);
            // Newer verified feed seq 2 removed the security pause!
            Assert.Null(rotUpdater.PeerListenerPause);
        }

        // 10. Upgrading to >= RequiredVersion clears a persisted ActiveSecurityPause on startup!
        // Re-seed an active pause requiring 0.9.4, then start NodeUpdateService at 0.9.4 -> pause clears!
        var pauseStatePath = Path.Combine(scratch.Paths.State, NodeUpdateService.StateFileName);
        var stateObj = JsonNode.Parse(File.ReadAllText(pauseStatePath))!.AsObject();
        stateObj["activeSecurityPause"] = new JsonObject
        {
            ["requiredVersion"] = "0.9.4",
            ["advisoryId"] = "MINNEX-SA-2027-001",
            ["scope"] = "node",
            ["detectedAt"] = "2027-02-02T00:00:00Z",
        };
        File.WriteAllText(pauseStatePath, stateObj.ToJsonString(NodeJson.Indented) + "\n");

        using (var upgradedUpdater = MakeUpdater("0.9.4"))
        {
            Assert.Null(upgradedUpdater.PeerListenerPause);
            Assert.Null(upgradedUpdater.ActiveSecurityPause);
        }

        await edgeApp.StopAsync();
    }

    sealed class StaticRedirectHandler(string location) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri(location, UriKind.Absolute);
            return Task.FromResult(resp);
        }
    }

    sealed class RecordingSupervisorLauncher : INodeUpgradeSupervisorLauncher
    {
        public PendingNodeUpgradeJournal? CapturedJournal { get; private set; }
        public bool InstallDirUntouchedBeforeSwap { get; private set; }
        public bool StagedDirPopulated { get; private set; }

        public Task<int?> LaunchSupervisorAndStopHostAsync(NodePaths paths, PendingNodeUpgradeJournal journal, CancellationToken ct)
        {
            CapturedJournal = journal;
            InstallDirUntouchedBeforeSwap = File.ReadAllText(Path.Combine(journal.InstallDir, "version.txt")) == "0.9.1";
            StagedDirPopulated = File.Exists(Path.Combine(journal.StagedDir, "version.txt"))
                && File.ReadAllText(Path.Combine(journal.StagedDir, "version.txt")) == "0.9.4";
            return Task.FromResult<int?>(424242);
        }
    }

    [Fact]
    public async Task Production_admin_update_writes_pending_upgrade_journal_before_rename_and_hands_off_to_supervisor()
    {
        await using var scratch = new Scratch();
        var rid = NodeUpdateEnvironment.DetectRid();
        var archive = BuildTarGz($"minnex-node-0.9.4-{rid}", new Dictionary<string, string>
        {
            ["version.txt"] = "0.9.4",
        });
        var archiveSha256 = Convert.ToHexStringLower(SHA256.HashData(archive));
        string feedJson = "";
        string revJson = "";
        string tsJson = "";

        var edgeBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        edgeBuilder.Configuration.Sources.Clear();
        edgeBuilder.Logging.ClearProviders();
        edgeBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var edgeApp = edgeBuilder.Build();
        edgeApp.MapGet("/updates/node/minnex-update.json", () => Results.Text(feedJson, "application/json"));
        edgeApp.MapGet("/updates/node/timestamp.json", () => Results.Text(tsJson, "application/json"));
        edgeApp.MapGet("/updates/revocations.json", () => Results.Text(revJson, "application/json"));
        edgeApp.MapGet("/updates/node/download/0.9.4/archive.tar.gz", () => Results.Bytes(archive, "application/gzip"));
        await edgeApp.StartAsync();
        var edgeBase = NodeTransports.ListenAddress(edgeApp).TrimEnd('/');

        var bundle = SignFeedWithNode24(new
        {
            format = "minnex.update-feed/1",
            app = "node",
            feedSequence = 1,
            publishedAt = "2027-02-01T12:00:00Z",
            revocationsUrl = $"{edgeBase}/updates/revocations.json",
            channels = new
            {
                latest = new
                {
                    version = "0.9.4",
                    artifacts = new Dictionary<string, object>
                    {
                        [$"{rid}:standalone-tarball"] = new
                        {
                            filename = "archive.tar.gz",
                            url = $"{edgeBase}/updates/node/download/0.9.4/archive.tar.gz",
                            sizeBytes = archive.Length,
                            sha256 = archiveSha256,
                        },
                    },
                },
            },
            releases = new object[]
            {
                new
                {
                    format = "minnex.release-manifest/1",
                    app = "node",
                    version = "0.9.4",
                    channel = "latest",
                    releasedAt = "2027-02-01T12:00:00Z",
                    category = "recommended",
                    platforms = new[] { "all" },
                    summary = "Supervisor handoff release.",
                    wireProtocolVersion = 1,
                },
            },
        });
        feedJson = bundle.FeedJson;
        revJson = bundle.RevocationsJson;
        tsJson = bundle.TimestampJson;

        var clock = new ManualTime(DefaultTestNow);
        var settings = NodeSettings.Load(scratch.Paths.Data);
        var tracker = new IdleTracker(clock);
        var drain = new NodeDrain(clock, tracker, () => { });
        var launcher = new RecordingSupervisorLauncher();

        using var updater = new NodeUpdateService(
            scratch.Paths, settings, drain, tracker,
            new NodeUpdateEnvironment("0.9.1", rid, "standalone-tarball", true, scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [bundle.RootAnchor], AllowLoopbackHttpFeed: true),
            time: clock,
            restartVerifier: null,
            supervisorLauncher: launcher);

        var res = await updater.ApplyRemoteUpdateAsync("0.9.4");
        Assert.Equal(202, res.HttpStatus);
        Assert.Equal("updating", res.Status);
        Assert.True(res.Drained);
        Assert.False(res.Swapped);
        Assert.False(string.IsNullOrEmpty(res.TransactionId));
        Assert.NotNull(launcher.CapturedJournal);
        Assert.True(launcher.InstallDirUntouchedBeforeSwap);
        Assert.True(launcher.StagedDirPopulated);

        var onDisk = PendingNodeUpgradeJournal.Read(scratch.Paths.State);
        Assert.NotNull(onDisk);
        Assert.Equal(res.TransactionId, onDisk!.TransactionId);
        Assert.Equal(PendingNodeUpgradeJournal.PhaseStaged, onDisk.Phase);
        // Old process must NOT overwrite pending-node-upgrade.json after spawn (the spawned supervisor owns it).
        Assert.Null(onDisk.SupervisorPid);
        Assert.Equal("0.9.1", onDisk.FromVersion);
        Assert.Equal("0.9.4", onDisk.TargetVersion);

        await edgeApp.StopAsync();
    }

    sealed class InspectingSupervisorLauncher(
        IHostApplicationLifetime lifetime,
        NodeDrain drain,
        Func<int> getReleasedCount) : INodeUpgradeSupervisorLauncher
    {
        public bool Launched { get; private set; }
        public bool StoppingBeforeLauncher { get; private set; }
        public bool DrainingBeforeLauncher { get; private set; }
        public int ReleasedBeforeLauncher { get; private set; }

        public Task<int?> LaunchSupervisorAndStopHostAsync(NodePaths paths, PendingNodeUpgradeJournal journal, CancellationToken ct)
        {
            Launched = true;
            StoppingBeforeLauncher = lifetime.ApplicationStopping.IsCancellationRequested;
            DrainingBeforeLauncher = drain.Draining;
            ReleasedBeforeLauncher = getReleasedCount();
            return Task.FromResult<int?>(515151);
        }
    }

    [Fact]
    public async Task Real_system_clock_DrainWatcher_keeps_live_host_alive_on_507_and_never_stops_before_supervisor_launch()
    {
        await using var scratch = new Scratch();
        NodeSettings.Load(scratch.Paths.Data).Save(scratch.Paths.Data);
        var rid = NodeUpdateEnvironment.DetectRid();
        var archive = BuildTarGz($"minnex-node-0.9.8-{rid}", new Dictionary<string, string>
        {
            ["version.txt"] = "0.9.8",
        });
        var archiveSha256 = Convert.ToHexStringLower(SHA256.HashData(archive));
        string feedJson = "";
        string revJson = "";
        string tsJson = "";

        var edgeBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        edgeBuilder.Configuration.Sources.Clear();
        edgeBuilder.Logging.ClearProviders();
        edgeBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var edgeApp = edgeBuilder.Build();
        edgeApp.MapGet("/updates/node/minnex-update.json", () => Results.Text(feedJson, "application/json"));
        edgeApp.MapGet("/updates/node/timestamp.json", () => Results.Text(tsJson, "application/json"));
        edgeApp.MapGet("/updates/revocations.json", () => Results.Text(revJson, "application/json"));
        edgeApp.MapGet("/updates/node/download/0.9.8/archive.tar.gz", () => Results.Bytes(archive, "application/gzip"));
        await edgeApp.StartAsync();
        var edgeBase = NodeTransports.ListenAddress(edgeApp).TrimEnd('/');

        var nowUtc = DateTimeOffset.UtcNow;
        var pubIso = nowUtc.AddMinutes(-5).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var bundle = SignFeedWithNode24(new
        {
            format = "minnex.update-feed/1",
            app = "node",
            feedSequence = 1,
            publishedAt = pubIso,
            revocationsUrl = $"{edgeBase}/updates/revocations.json",
            channels = new
            {
                latest = new
                {
                    version = "0.9.8",
                    artifacts = new Dictionary<string, object>
                    {
                        [$"{rid}:standalone-tarball"] = new
                        {
                            filename = "archive.tar.gz",
                            url = $"{edgeBase}/updates/node/download/0.9.8/archive.tar.gz",
                            sizeBytes = archive.Length,
                            sha256 = archiveSha256,
                        },
                    },
                },
            },
            releases = new object[]
            {
                new
                {
                    format = "minnex.release-manifest/1",
                    app = "node",
                    version = "0.9.8",
                    channel = "latest",
                    releasedAt = pubIso,
                    category = "migration",
                    platforms = new[] { "all" },
                    summary = "Migration requiring pre-update snapshot.",
                    migration = new
                    {
                        fromSchemaVersions = new Dictionary<string, int> { ["dataSchemaVersion"] = 1 },
                        toSchemaVersions = new Dictionary<string, int> { ["dataSchemaVersion"] = 2 },
                        estimatedDurationSeconds = 5,
                        description = "Upgrade node schema to v2.",
                        downgradeSupported = false,
                    },
                    wireProtocolVersion = 1,
                },
            },
        },
        certNotBefore: nowUtc.AddDays(-30).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        certNotAfter: nowUtc.AddDays(300).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        timestampPublishedAt: pubIso,
        timestampExpiresAt: nowUtc.AddDays(7).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        revPublishedAt: nowUtc.AddDays(-1).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        rootNotBefore: nowUtc.AddYears(-1).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        rootNotAfter: nowUtc.AddYears(5).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        feedJson = bundle.FeedJson;
        revJson = bundle.RevocationsJson;
        tsJson = bundle.TimestampJson;

        // Part A: 507 migration_insufficient_disk_space under real TimeProvider.System + DrainWatcher MUST keep host alive!
        var releasedA = 0;
        var transportA = new LoopbackTokenTransport(scratch.Paths.State);
        var hostA = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transportA,
            NodeSettings.Load(scratch.Paths.Data),
            time: TimeProvider.System,
            releaseInstance: () => Interlocked.Increment(ref releasedA),
            tailscale: NoTailscale.Instance,
            mdnsPacketSink: _ => { },
            defaultComputerName: () => "RealClockNodeA",
            updateEnvironment: new NodeUpdateEnvironment(
                "0.9.7", rid, "standalone-tarball", true, scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [bundle.RootAnchor],
                AllowLoopbackHttpFeed: true,
                MigrationFsOps: new MigrationFsOps
                {
                    ProbeCow = _ => new CowProbeResult(false, CowReflinkStrategy.None),
                    GetAvailableFreeBytes = _ =>
                    {
                        // Simulate >250ms preflight (>2x DrainWatcher's 100ms tick) before failing ENOSPC!
                        Thread.Sleep(250);
                        return 1024;
                    },
                }),
            upgradeSupervisorLauncher: new RecordingSupervisorLauncher());
        await hostA.StartAsync();
        try
        {
            var lifetimeA = hostA.Services.GetRequiredService<IHostApplicationLifetime>();
            var drainA = hostA.Services.GetRequiredService<NodeDrain>();
            var updaterA = hostA.Services.GetRequiredService<NodeUpdateService>();

            var res507 = await updaterA.ApplyRemoteUpdateAsync("0.9.8");
            Assert.Equal(507, res507.HttpStatus);
            Assert.Equal("migration_insufficient_disk_space", res507.Code);
            Assert.False(res507.Drained);

            // Wait >300ms under real TimeProvider.System: DrainWatcher must NEVER stop the host!
            await Task.Delay(300);
            Assert.False(lifetimeA.ApplicationStopping.IsCancellationRequested, "Host must stay alive after 507 preflight failure!");
            Assert.False(drainA.Draining);
            Assert.False(drainA.RefusingNewWork);
            Assert.Equal(0, releasedA);

            // Live host still serves HTTP 200 /health ("ok") cleanly!
            using var localClient = new HttpClient { BaseAddress = new Uri(NodeTransports.ListenAddress(hostA)) };
            var healthResp = await localClient.GetFromJsonAsync<JsonElement>("/health");
            Assert.Equal("ok", healthResp.GetProperty("status").GetString());
        }
        finally
        {
            await hostA.StopAsync();
            await hostA.DisposeAsync();
        }

        // Part B: Successful upgrade with >300ms snapshot under real TimeProvider.System MUST NOT fire
        // StopApplication or release SingleInstanceLock before LaunchSupervisorAndStopHostAsync runs!
        await using var scratchB = new Scratch();
        NodeSettings.Load(scratchB.Paths.Data).Save(scratchB.Paths.Data);
        var releasedB = 0;
        InspectingSupervisorLauncher? inspectingLauncher = null;
        var hostB = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratchB.Paths,
            new LoopbackTokenTransport(scratchB.Paths.State),
            NodeSettings.Load(scratchB.Paths.Data),
            time: TimeProvider.System,
            releaseInstance: () => Interlocked.Increment(ref releasedB),
            tailscale: NoTailscale.Instance,
            mdnsPacketSink: _ => { },
            defaultComputerName: () => "RealClockNodeB",
            updateEnvironment: new NodeUpdateEnvironment(
                "0.9.7", rid, "standalone-tarball", true, scratchB.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [bundle.RootAnchor],
                AllowLoopbackHttpFeed: true,
                MigrationFsOps: new MigrationFsOps
                {
                    ProbeCow = _ => new CowProbeResult(false, CowReflinkStrategy.None),
                    GetAvailableFreeBytes = _ =>
                    {
                        Thread.Sleep(350);
                        return 10L * 1024 * 1024 * 1024;
                    },
                }),
            upgradeSupervisorLauncher: new DeferredLauncher(() => inspectingLauncher!));
        var lifetimeB = hostB.Services.GetRequiredService<IHostApplicationLifetime>();
        var drainB = hostB.Services.GetRequiredService<NodeDrain>();
        inspectingLauncher = new InspectingSupervisorLauncher(lifetimeB, drainB, () => Volatile.Read(ref releasedB));
        var stoppedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifetimeB.ApplicationStopping.Register(() => stoppedB.TrySetResult());

        await hostB.StartAsync();
        try
        {
            var updaterB = hostB.Services.GetRequiredService<NodeUpdateService>();
            var res202 = await updaterB.ApplyRemoteUpdateAsync("0.9.8");
            Assert.Equal(202, res202.HttpStatus);
            Assert.True(res202.Drained);
            Assert.True(inspectingLauncher.Launched);
            Assert.False(inspectingLauncher.StoppingBeforeLauncher, "DrainWatcher must NEVER stop host before supervisor launch!");
            Assert.False(inspectingLauncher.DrainingBeforeLauncher, "Terminal drain must NOT arm before supervisor launch!");
            Assert.Equal(0, inspectingLauncher.ReleasedBeforeLauncher);

            // After successful handoff, SingleInstanceLock is released and DrainWatcher stops the host cleanly!
            Assert.Equal(1, Volatile.Read(ref releasedB));
            Assert.True(drainB.Draining);
            await stoppedB.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await hostB.StopAsync();
            await hostB.DisposeAsync();
        }

        await edgeApp.StopAsync();
    }

    sealed class DeferredLauncher(Func<INodeUpgradeSupervisorLauncher> factory) : INodeUpgradeSupervisorLauncher
    {
        public Task<int?> LaunchSupervisorAndStopHostAsync(NodePaths paths, PendingNodeUpgradeJournal journal, CancellationToken ct) =>
            factory().LaunchSupervisorAndStopHostAsync(paths, journal, ct);
    }

    [Fact]
    public async Task NodeMigrationHook_allows_0_9_9_after_0_9_8_rollback_while_escalating_repeat_0_9_8()
    {
        await using var scratch = new Scratch();
        NodeSettings.Load(scratch.Paths.Data).Save(scratch.Paths.Data);

        var v1 = new StorageContract
        {
            App = "node",
            DataSchemaVersion = 1,
            SqliteDatabases = [],
            NoteFormatVersion = 0,
            BackupGlobs = ["settings.json"],
            ExcludeGlobs = [".backups/**"],
        };
        var v2 = v1 with { DataSchemaVersion = 2 };

        // 1. 0.9.7 baseline at schema v1.
        var boot097 = await NodeMigrationHook.RunStartupMigrationHookAsync(scratch.Paths, "0.9.7", v1);
        Assert.False(boot097.MigrationRan);

        // 2. Broken 0.9.8 fails schema v1 -> v2 migration and rolls back (BootFailureCount = 1).
        var fail098 = await NodeMigrationHook.RunStartupMigrationHookAsync(
            scratch.Paths,
            "0.9.8",
            v2,
            migrateAsync: (_, _) => throw new InvalidOperationException("broken 0.9.8 migration"));
        Assert.True(fail098.MigrationRan);
        Assert.Equal(GuardedMigrationOutcome.RolledBack, fail098.MigrationOutcome);

        // 3. Restored 0.9.7 boots cleanly without escalating BootFailureCount.
        var restored097 = await NodeMigrationHook.RunStartupMigrationHookAsync(scratch.Paths, "0.9.7", v1);
        Assert.Equal(MigrationRecoveryOutcome.RolledBack, restored097.RecoveryOutcome);
        Assert.True(restored097.IsRestoredPreviousVersion);
        Assert.False(restored097.MigrationRan);

        // 4. Repeated boot of the SAME broken 0.9.8 still escalates to AutoFallbackPrev!
        var repeat098 = await NodeMigrationHook.RunStartupMigrationHookAsync(scratch.Paths, "0.9.8", v2);
        Assert.Equal(MigrationRecoveryOutcome.AutoFallbackPrev, repeat098.RecoveryOutcome);
        Assert.False(repeat098.MigrationRan);

        // 5. Fixed 0.9.9 supersedes 0.9.8's rolled_back journal and migrates cleanly!
        var ran099 = false;
        var fix099 = await NodeMigrationHook.RunStartupMigrationHookAsync(
            scratch.Paths,
            "0.9.9",
            v2,
            migrateAsync: (_, _) =>
            {
                ran099 = true;
                return Task.CompletedTask;
            });
        Assert.True(ran099);
        Assert.True(fix099.MigrationRan);
        Assert.Equal(GuardedMigrationOutcome.Committed, fix099.MigrationOutcome);

        var recorded = NodeMigrationHook.ReadRecordedSchemaState(scratch.Paths.State, scratch.Paths.Data, v2);
        Assert.Equal(2, recorded.SchemaVersion);
        Assert.Equal("0.9.9", recorded.AppVersion);
    }

    [Fact]
    public void Resolver_evaluates_security_metadata_on_manual_and_migration_releases_and_VerifyReleaseCertificate_defaults_to_feed_purpose()
    {
        var feedManualSec = new UpdateFeedDocument(
            Format: UpdateFeedVerifier.UpdateFeedFormat,
            App: "node",
            FeedSequence: 10,
            PublishedAt: DefaultTestNow,
            RevocationsUrl: UpdateTrustAnchors.DefaultRevocationsUrl,
            Latest: new FeedChannelHead("0.9.8", new Dictionary<string, FeedArtifactEntry>(StringComparer.Ordinal)
            {
                ["linux-x64:standalone-tarball"] = new("minnex-node.tar.gz", "https://minnex.app/a.tar.gz", 10, new string('a', 64), null, null, null, null),
            }),
            Beta: null,
            Releases:
            [
                new ReleaseManifest(
                    Format: UpdateFeedVerifier.ReleaseManifestFormat,
                    App: "node",
                    Version: "0.9.8",
                    Channel: "latest",
                    ReleasedAt: DefaultTestNow,
                    Category: "manual",
                    Platforms: ["all"],
                    Summary: "Manual installer + critical node security fix.",
                    Security: new ReleaseSecurityMeta("node", "MINNEX-SA-2027-005", PauseSurfaceUntilUpdated: true),
                    Migration: null,
                    ManualInstallBelowVersion: "0.9.8",
                    ManualReason: "New installer layout required.",
                    WireProtocolVersion: 2,
                    MinCompatibleHostVersion: null,
                    MaxCompatibleHostVersion: null),
            ],
            SigningCert: null!,
            Signatures: null!);

        var manualSecPlan = UpdateUrgencyResolver.Resolve(feedManualSec, new UpdateResolutionContext(
            InstalledVersion: "0.9.7",
            Channel: "latest",
            TargetRid: "linux-x64",
            InstallKind: "standalone-tarball",
            Capabilities: new NodeUpdateCapabilities(NodePairedOrListening: true)));

        Assert.Equal("update_available", manualSecPlan.Action);
        Assert.Equal("manual", manualSecPlan.EffectiveCategory);
        Assert.True(manualSecPlan.PausePeerListenerUntilUpdated);
        Assert.Equal("MINNEX-SA-2027-005", manualSecPlan.AdvisoryId);
        Assert.Equal("0.9.8", manualSecPlan.SecurityRequiredVersion);
        Assert.Equal(["node"], manualSecPlan.PauseSurfaces);

        var feedMigrationSec = feedManualSec with
        {
            Releases =
            [
                new ReleaseManifest(
                    Format: UpdateFeedVerifier.ReleaseManifestFormat,
                    App: "node",
                    Version: "0.9.8",
                    Channel: "latest",
                    ReleasedAt: DefaultTestNow,
                    Category: "migration",
                    Platforms: ["all"],
                    Summary: "Migration + critical node security fix.",
                    Security: new ReleaseSecurityMeta("node", "MINNEX-SA-2027-006", PauseSurfaceUntilUpdated: true),
                    Migration: new ReleaseMigrationMeta(
                        new Dictionary<string, int> { ["dataSchemaVersion"] = 1 },
                        new Dictionary<string, int> { ["dataSchemaVersion"] = 2 },
                        15,
                        "Schema v2",
                        false),
                    ManualInstallBelowVersion: null,
                    ManualReason: null,
                    WireProtocolVersion: 2,
                    MinCompatibleHostVersion: null,
                    MaxCompatibleHostVersion: null),
            ],
        };

        var migSecPlan = UpdateUrgencyResolver.Resolve(feedMigrationSec, new UpdateResolutionContext(
            InstalledVersion: "0.9.7",
            Channel: "latest",
            TargetRid: "linux-x64",
            InstallKind: "standalone-tarball",
            Capabilities: new NodeUpdateCapabilities(NodePairedOrListening: true)));

        Assert.Equal("security", migSecPlan.EffectiveCategory);
        Assert.True(migSecPlan.RequiresMigrationSnapshot);
        Assert.False(migSecPlan.AutoInstallAllowed);
        Assert.True(migSecPlan.PausePeerListenerUntilUpdated);
        Assert.Equal("MINNEX-SA-2027-006", migSecPlan.AdvisoryId);
        Assert.Equal(["node"], migSecPlan.PauseSurfaces);

        // VerifyReleaseCertificate with omitted allowedPurposes MUST default to ["update-feed-signing"]!
        var bundle = SignFeedWithNode24(new
        {
            format = "minnex.update-feed/1",
            app = "node",
            feedSequence = 1,
            publishedAt = "2027-02-01T12:00:00Z",
            revocationsUrl = "https://minnex.app/updates/revocations.json",
            channels = new { latest = new { version = "0.9.8", artifacts = new { } } },
            releases = Array.Empty<object>(),
        });
        using var tsDoc = JsonDocument.Parse(bundle.TimestampJson);
        using var feedDoc = JsonDocument.Parse(bundle.FeedJson);
        var tsCertRes = UpdateFeedVerifier.VerifyReleaseCertificate(
            tsDoc.RootElement.GetProperty("signingCert"),
            [bundle.RootAnchor],
            referenceTime: DefaultTestNow,
            now: DefaultTestNow);
        Assert.False(tsCertRes.Ok);
        Assert.Equal("cert_wrong_purpose", tsCertRes.Code);

        var feedCertRes = UpdateFeedVerifier.VerifyReleaseCertificate(
            feedDoc.RootElement.GetProperty("signingCert"),
            [bundle.RootAnchor],
            referenceTime: DefaultTestNow,
            now: DefaultTestNow);
        Assert.True(feedCertRes.Ok, feedCertRes.Reason);
    }

    [Fact]
    public async Task Remote_admin_update_aborts_with_503_drain_timeout_before_snapshot_or_swap_when_single_local_job_is_held()
    {
        await using var scratch = new Scratch();
        const string rid = "linux-x64";
        await File.WriteAllTextAsync(Path.Combine(scratch.InstallDir, "version.txt"), "0.9.1");
        await File.WriteAllTextAsync(Path.Combine(scratch.InstallDir, "minnex-node"), "old-binary-0.9.1");

        var archiveBytes = BuildTarGz($"minnex-node-0.9.4-{rid}", new Dictionary<string, string>
        {
            ["version.txt"] = "0.9.4",
            ["minnex-node"] = "new-binary-0.9.4",
        });
        var archiveSha = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));

        var edgeBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        edgeBuilder.Configuration.Sources.Clear();
        edgeBuilder.Logging.ClearProviders();
        edgeBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var edgeApp = edgeBuilder.Build();
        string? feedJson = null, revJson = null, tsJson = null;
        edgeApp.MapGet("/updates/node/minnex-update.json", () => Results.Text(feedJson!, "application/json"));
        edgeApp.MapGet("/updates/revocations.json", () => Results.Text(revJson!, "application/json"));
        edgeApp.MapGet("/updates/node/timestamp.json", () => Results.Text(tsJson!, "application/json"));
        edgeApp.MapGet("/updates/node/download/0.9.4/archive.tar.gz", () => Results.Bytes(archiveBytes, "application/gzip"));
        await edgeApp.StartAsync();

        try
        {
            var edgeBase = NodeTransports.ListenAddress(edgeApp).TrimEnd('/');
            var signed = SignFeedWithNode24(new
            {
                format = "minnex.update-feed/1",
                app = "node",
                feedSequence = 1,
                publishedAt = "2027-02-01T12:00:00Z",
                revocationsUrl = $"{edgeBase}/updates/revocations.json",
                channels = new
                {
                    latest = new
                    {
                        version = "0.9.4",
                        artifacts = new Dictionary<string, object>
                        {
                            [$"{rid}:standalone-tarball"] = new
                            {
                                filename = "archive.tar.gz",
                                url = $"{edgeBase}/updates/node/download/0.9.4/archive.tar.gz",
                                sizeBytes = archiveBytes.Length,
                                sha256 = archiveSha,
                            },
                        },
                    },
                },
                releases = new object[]
                {
                    new
                    {
                        format = "minnex.release-manifest/1",
                        app = "node",
                        version = "0.9.4",
                        channel = "latest",
                        releasedAt = "2027-02-01T12:00:00Z",
                        category = "recommended",
                        platforms = new[] { "all" },
                        summary = "Drain timeout safety verification.",
                        wireProtocolVersion = 1,
                    },
                },
            });
            feedJson = signed.FeedJson;
            revJson = signed.RevocationsJson;
            tsJson = signed.TimestampJson;

            var settings = NodeSettings.Load(scratch.Paths.Data) with
            {
                Updates = new NodeUpdateSettings(Enabled: true, Channel: "latest", OfflineOnly: false),
            };
            settings.SecurityPolicy = TestStageOutputs.PolicyWith(
                bindAddress: "127.0.0.1",
                acceptCompute: true,
                allowRemoteAdmin: true);
            settings.Save(scratch.Paths.Data);

            var jobEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseJob = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockingEngine = new BlockingLocalEngine(jobEntered, releaseJob);

            var updateEnv = new NodeUpdateEnvironment(
                InstalledVersion: "0.9.1",
                TargetRid: rid,
                InstallKind: "standalone-tarball",
                IsStandalone: true,
                InstallDirectory: scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [signed.RootAnchor],
                AllowLoopbackHttpFeed: true,
                DrainWaitTimeout: TimeSpan.FromMilliseconds(350));

            var transport = new LoopbackTokenTransport(scratch.Paths.State);
            var clock = new ManualTime(DefaultTestNow);
            await using var host = NodeHost.Build(
                new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
                scratch.Paths,
                transport,
                settings,
                time: clock,
                mdnsPacketSink: _ => { },
                tailscale: NoTailscale.Instance,
                defaultComputerName: () => "Home Server",
                libraryEngine: blockingEngine,
                updateEnvironment: updateEnv,
                updateRestartVerifier: new StubRestartVerifier(healthy: true));
            await host.StartAsync();

            try
            {
                var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
                var (_, adminToken) = gateway.StateStore.AddDevice(
                    "Laptop",
                    "desktop",
                    approvedGrants: [Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AdminUpdate()]);
                var gwBase = $"https://127.0.0.1:{gateway.ListeningPort!.Value}";
                using var localHttp = new HttpClient { BaseAddress = new Uri(transport.Started(host).Url!) };
                localHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", transport.Token);
                using var gwClient = CreateGatewayHttpsClient();

                // Hold ONE single local /v1/library/analyze job in flight.
                var payload = Pool.LibraryAnalyzeContract.ToJson(new Pool.LibraryAnalyzeRequest(
                    [new Pool.LibraryAnalyzeItem("block-1", [0xFF, 0xD8, 0xFF, 0xE0])],
                    ["visual"]));
                var localJobTask = localHttp.PostAsJsonAsync("/v1/library/analyze", payload, NodeJson.Options);
                await jobEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

                // Trigger remote admin update -> MUST drain-timeout with 503 drain_timeout before snapshot/swap!
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/admin/update")
                {
                    Content = JsonContent.Create(new { targetVersion = "0.9.4" }),
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
                using var resp = await gwClient.SendAsync(req);
                var respText = await resp.Content.ReadAsStringAsync();
                Assert.True(resp.StatusCode == HttpStatusCode.ServiceUnavailable, $"Expected 503 drain_timeout, got {(int)resp.StatusCode}: {respText}");
                var body = JsonNode.Parse(respText)!.AsObject();
                Assert.Equal("drain_timeout", (string?)body?["error"]?["code"]);

                // Install directory MUST remain completely untouched (zero swap!) and live host MUST recover to healthy!
                Assert.Equal("0.9.1", await File.ReadAllTextAsync(Path.Combine(scratch.InstallDir, "version.txt")));
                var health = await localHttp.GetFromJsonAsync<JsonObject>("/health");
                Assert.Equal("ok", (string?)health?["status"]);

                releaseJob.SetResult();
                using var jobResp = await localJobTask;
                Assert.Equal(HttpStatusCode.OK, jobResp.StatusCode);
            }
            finally
            {
                await host.StopAsync();
            }
        }
        finally
        {
            await edgeApp.StopAsync();
        }
    }

    [Fact]
    public async Task Standalone_update_check_and_download_attach_bounded_headers_only_on_hop_zero_and_strip_across_redirects()
    {
        await using var scratch = new Scratch();
        var rid = NodeUpdateEnvironment.DetectRid();
        await File.WriteAllTextAsync(Path.Combine(scratch.InstallDir, "version.txt"), "0.9.1");

        var archiveBytes = BuildTarGz($"minnex-node-0.9.4-{rid}", new Dictionary<string, string>
        {
            ["version.txt"] = "0.9.4",
            ["minnex-node"] = "#!/bin/sh\necho 0.9.4\n",
        });
        var archiveSha = Convert.ToHexStringLower(SHA256.HashData(archiveBytes));

        var revocationsCustomHeaders = new List<Dictionary<string, string>>();
        var timestampCustomHeaders = new List<Dictionary<string, string>>();
        var feedHop0Headers = new List<Dictionary<string, string>>();
        var feedRedirectHopHeaders = new List<Dictionary<string, string>>();
        var downloadHop0Headers = new List<Dictionary<string, string>>();
        var cdnRedirectHopHeaders = new List<Dictionary<string, string>>();

        var redirectFeedSameOrigin = false;
        string? downloadRedirectOverride = null;
        string? feedJson = null;
        string? revJson = null;
        string? tsJson = null;

        static Dictionary<string, string> ExtractMinnexHeaders(IHeaderDictionary headers)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in headers)
            {
                if (kv.Key.StartsWith("x-minnex-", StringComparison.OrdinalIgnoreCase))
                    dict[kv.Key.ToLowerInvariant()] = kv.Value.ToString();
            }
            return dict;
        }

        // Separate mock CDN server on a distinct loopback port simulating GitHub Release CDN redirect target.
        var cdnBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        cdnBuilder.Configuration.Sources.Clear();
        cdnBuilder.Logging.ClearProviders();
        cdnBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var cdnApp = cdnBuilder.Build();
        cdnApp.MapGet("/cdn/releases/v0.9.4/archive.tar.gz", (HttpContext ctx) =>
        {
            lock (cdnRedirectHopHeaders)
                cdnRedirectHopHeaders.Add(ExtractMinnexHeaders(ctx.Request.Headers));
            return Results.Bytes(archiveBytes, "application/gzip");
        });
        await cdnApp.StartAsync();
        var cdnBase = NodeTransports.ListenAddress(cdnApp).TrimEnd('/');

        var edgeBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        edgeBuilder.Configuration.Sources.Clear();
        edgeBuilder.Logging.ClearProviders();
        edgeBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var edgeApp = edgeBuilder.Build();
        edgeApp.MapGet("/updates/revocations.json", (HttpContext ctx) =>
        {
            lock (revocationsCustomHeaders)
                revocationsCustomHeaders.Add(ExtractMinnexHeaders(ctx.Request.Headers));
            return Results.Text(revJson!, "application/json");
        });
        edgeApp.MapGet("/updates/node/timestamp.json", (HttpContext ctx) =>
        {
            lock (timestampCustomHeaders)
                timestampCustomHeaders.Add(ExtractMinnexHeaders(ctx.Request.Headers));
            return Results.Text(tsJson!, "application/json");
        });
        edgeApp.MapGet("/updates/node/minnex-update.json", (HttpContext ctx) =>
        {
            lock (feedHop0Headers)
                feedHop0Headers.Add(ExtractMinnexHeaders(ctx.Request.Headers));
            if (redirectFeedSameOrigin)
            {
                ctx.Response.StatusCode = StatusCodes.Status302Found;
                ctx.Response.Headers.Location = "/updates/node/minnex-update-v1.json";
                return Results.Empty;
            }
            return Results.Text(feedJson!, "application/json");
        });
        edgeApp.MapGet("/updates/node/minnex-update-v1.json", (HttpContext ctx) =>
        {
            lock (feedRedirectHopHeaders)
                feedRedirectHopHeaders.Add(ExtractMinnexHeaders(ctx.Request.Headers));
            return Results.Text(feedJson!, "application/json");
        });
        edgeApp.MapGet("/updates/node/download/0.9.4/archive.tar.gz", (HttpContext ctx) =>
        {
            lock (downloadHop0Headers)
                downloadHop0Headers.Add(ExtractMinnexHeaders(ctx.Request.Headers));
            ctx.Response.StatusCode = StatusCodes.Status302Found;
            ctx.Response.Headers.Location = downloadRedirectOverride ?? $"{cdnBase}/cdn/releases/v0.9.4/archive.tar.gz";
            return Results.Empty;
        });
        await edgeApp.StartAsync();

        try
        {
            var edgeBase = NodeTransports.ListenAddress(edgeApp).TrimEnd('/');
            var signed = SignFeedWithNode24(new
            {
                format = "minnex.update-feed/1",
                app = "node",
                feedSequence = 1,
                publishedAt = "2027-02-01T12:00:00Z",
                revocationsUrl = $"{edgeBase}/updates/revocations.json",
                channels = new
                {
                    latest = new
                    {
                        version = "0.9.4",
                        artifacts = new Dictionary<string, object>
                        {
                            [$"{rid}:standalone-tarball"] = new
                            {
                                filename = "archive.tar.gz",
                                url = $"{edgeBase}/updates/node/download/0.9.4/archive.tar.gz",
                                sizeBytes = archiveBytes.Length,
                                sha256 = archiveSha,
                            },
                        },
                    },
                },
                releases = new object[]
                {
                    new
                    {
                        format = "minnex.release-manifest/1",
                        app = "node",
                        version = "0.9.4",
                        channel = "latest",
                        releasedAt = "2027-02-01T12:00:00Z",
                        category = "recommended",
                        platforms = new[] { "all" },
                        summary = "Standalone bounded header verification.",
                        wireProtocolVersion = 1,
                    },
                },
            });
            feedJson = signed.FeedJson;
            revJson = signed.RevocationsJson;
            tsJson = signed.TimestampJson;

            var settings = NodeSettings.Load(scratch.Paths.Data) with
            {
                Updates = new NodeUpdateSettings(Enabled: true, Channel: "latest", OfflineOnly: false),
            };
            var clock = new ManualTime(DefaultTestNow);

            NodeUpdateService CreateUpdater(IUpdateRestartVerifier? verifier = null)
            {
                var tracker = new IdleTracker(clock);
                var drain = new NodeDrain(clock, tracker, () => { });
                return new NodeUpdateService(
                    scratch.Paths,
                    settings,
                    drain,
                    tracker,
                    new NodeUpdateEnvironment(
                        InstalledVersion: "0.9.1",
                        TargetRid: rid,
                        InstallKind: "standalone-tarball",
                        IsStandalone: true,
                        InstallDirectory: scratch.InstallDir,
                        FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                        TrustAnchors: [signed.RootAnchor],
                        AllowLoopbackHttpFeed: true),
                    time: clock,
                    restartVerifier: verifier);
            }

            // 1. First check (redirectFeedSameOrigin == true):
            //    - hop 0 on minnex-update.json receives x-minnex-version, x-minnex-target (<rid>:standalone), x-minnex-initial: "1"
            //    - hop 1 same-origin redirect receives ZERO x-minnex-* headers
            //    - revocations.json and timestamp.json receive ZERO x-minnex-* headers
            //    - node-updates.json persists initialCheckSent: true
            redirectFeedSameOrigin = true;
            using (var updater1 = CreateUpdater())
            {
                var check1 = await updater1.CheckForUpdatesAsync();
                Assert.True(check1.Ok, check1.ErrorMessage);
            }

            Assert.All(revocationsCustomHeaders, Assert.Empty);
            Assert.All(timestampCustomHeaders, Assert.Empty);
            var firstFeedHeaders = Assert.Single(feedHop0Headers);
            Assert.Equal("0.9.1", firstFeedHeaders["x-minnex-version"]);
            Assert.Equal($"{rid}:standalone", firstFeedHeaders["x-minnex-target"]);
            Assert.Equal("1", firstFeedHeaders["x-minnex-initial"]);
            Assert.Empty(Assert.Single(feedRedirectHopHeaders));

            var persistedState = JsonNode.Parse(
                await File.ReadAllTextAsync(Path.Combine(scratch.Paths.State, NodeUpdateService.StateFileName)))!.AsObject();
            Assert.True(persistedState["initialCheckSent"]!.GetValue<bool>());

            // 2. New NodeUpdateService instance hydrated from disk sends x-minnex-initial: "0" on second check.
            redirectFeedSameOrigin = false;
            using (var updater2 = CreateUpdater(new StubRestartVerifier(healthy: true)))
            {
                var check2 = await updater2.CheckForUpdatesAsync();
                Assert.True(check2.Ok, check2.ErrorMessage);
                Assert.Equal(2, feedHop0Headers.Count);
                Assert.Equal("0", feedHop0Headers[1]["x-minnex-initial"]);
                Assert.Equal("0.9.1", feedHop0Headers[1]["x-minnex-version"]);
                Assert.Equal($"{rid}:standalone", feedHop0Headers[1]["x-minnex-target"]);

                // 3. Untrusted cross-host redirect on artifact download is still rejected with redirect_cross_host!
                downloadRedirectOverride = "https://evil.example/payload.tar.gz";
                var rejectedDownload = await updater2.ApplyRemoteUpdateAsync("0.9.4");
                Assert.Equal(502, rejectedDownload.HttpStatus);
                Assert.Equal("redirect_cross_host", rejectedDownload.Code);

                // 4. Redirected artifact download attaches x-minnex-from-version and x-minnex-target ONLY on hop 0
                //    to the update edge and strips ALL x-minnex-* headers on hop 1 to the CDN endpoint!
                downloadRedirectOverride = null;
                downloadHop0Headers.Clear();
                cdnRedirectHopHeaders.Clear();

                var applied = await updater2.ApplyRemoteUpdateAsync("0.9.4");
                Assert.Equal(202, applied.HttpStatus);

                var dlHop0 = Assert.Single(downloadHop0Headers);
                Assert.Equal("0.9.1", dlHop0["x-minnex-from-version"]);
                Assert.Equal($"{rid}:standalone", dlHop0["x-minnex-target"]);
                Assert.False(dlHop0.ContainsKey("x-minnex-initial"));
                Assert.False(dlHop0.ContainsKey("x-minnex-version"));

                var cdnHop1 = Assert.Single(cdnRedirectHopHeaders);
                Assert.Empty(cdnHop1);
            }

            // 5. Legacy node-updates.json without initialCheckSent property but with lastFeedSequence > 0
            //    treats the installation as already initialized and sends x-minnex-initial: "0".
            await using (var legacyScratch = new Scratch())
            {
                Directory.CreateDirectory(legacyScratch.Paths.State);
                await File.WriteAllTextAsync(
                    Path.Combine(legacyScratch.Paths.State, NodeUpdateService.StateFileName),
                    new JsonObject
                    {
                        ["format"] = NodeUpdateService.StateFormatId,
                        ["lastFeedSequence"] = 1,
                        ["lastRevocationSequence"] = 1,
                        ["lastTimestampSequence"] = 1,
                        ["cachedRevokedKeyIds"] = new JsonArray(),
                        ["rolledBackVersions"] = new JsonObject(),
                    }.ToJsonString());

                feedHop0Headers.Clear();
                var tracker = new IdleTracker(clock);
                var drain = new NodeDrain(clock, tracker, () => { });
                using var legacyUpdater = new NodeUpdateService(
                    legacyScratch.Paths,
                    settings,
                    drain,
                    tracker,
                    new NodeUpdateEnvironment(
                        InstalledVersion: "0.9.1",
                        TargetRid: rid,
                        InstallKind: "standalone-tarball",
                        IsStandalone: true,
                        InstallDirectory: legacyScratch.InstallDir,
                        FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                        TrustAnchors: [signed.RootAnchor],
                        AllowLoopbackHttpFeed: true),
                    time: clock);

                var legacyCheck = await legacyUpdater.CheckForUpdatesAsync();
                Assert.True(legacyCheck.Ok, legacyCheck.ErrorMessage);
                Assert.Equal("0", Assert.Single(feedHop0Headers)["x-minnex-initial"]);
            }

            // 6. Production HTTPS multi-hop chain (minnex.app -> github.com -> objects.githubusercontent.com)
            //    with AllowLoopbackHttpFeed: false attaches x-minnex-from-version + x-minnex-target ONLY to
            //    minnex.app (hop 0) and strips custom headers across both GitHub CDN hops!
            await using (var prodScratch = new Scratch())
            {
                await File.WriteAllTextAsync(Path.Combine(prodScratch.InstallDir, "version.txt"), "0.9.1");
                var prodSigned = SignFeedWithNode24(new
                {
                    format = "minnex.update-feed/1",
                    app = "node",
                    feedSequence = 1,
                    publishedAt = "2027-02-01T12:00:00Z",
                    revocationsUrl = UpdateTrustAnchors.DefaultRevocationsUrl,
                    channels = new
                    {
                        latest = new
                        {
                            version = "0.9.4",
                            artifacts = new Dictionary<string, object>
                            {
                                [$"{rid}:standalone-tarball"] = new
                                {
                                    filename = "archive.tar.gz",
                                    url = "https://minnex.app/updates/node/download/0.9.4/archive.tar.gz",
                                    sizeBytes = archiveBytes.Length,
                                    sha256 = archiveSha,
                                },
                            },
                        },
                    },
                    releases = new object[]
                    {
                        new
                        {
                            format = "minnex.release-manifest/1",
                            app = "node",
                            version = "0.9.4",
                            channel = "latest",
                            releasedAt = "2027-02-01T12:00:00Z",
                            category = "recommended",
                            platforms = new[] { "all" },
                            summary = "Production HTTPS multi-hop redirect verification.",
                            wireProtocolVersion = 1,
                        },
                    },
                });

                var recordedHops = new List<(string Uri, Dictionary<string, string> Headers)>();
                using var handler = new ScriptedHttpsUpdateHandler((req) =>
                {
                    var url = req.RequestUri!.AbsoluteUri;
                    var hdrs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var h in req.Headers)
                    {
                        if (h.Key.StartsWith("x-minnex-", StringComparison.OrdinalIgnoreCase))
                            hdrs[h.Key.ToLowerInvariant()] = string.Join(",", h.Value);
                    }
                    recordedHops.Add((url, hdrs));

                    return url switch
                    {
                        UpdateTrustAnchors.DefaultRevocationsUrl => new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(prodSigned.RevocationsJson, Encoding.UTF8, "application/json"),
                        },
                        UpdateTrustAnchors.DefaultNodeTimestampUrl => new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(prodSigned.TimestampJson, Encoding.UTF8, "application/json"),
                        },
                        UpdateTrustAnchors.DefaultNodeFeedUrl => new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new StringContent(prodSigned.FeedJson, Encoding.UTF8, "application/json"),
                        },
                        "https://minnex.app/updates/node/download/0.9.4/archive.tar.gz" => new HttpResponseMessage(HttpStatusCode.Found)
                        {
                            Headers = { Location = new Uri("https://github.com/ZarK/minnex.node/releases/download/v0.9.4/archive.tar.gz") },
                        },
                        "https://github.com/ZarK/minnex.node/releases/download/v0.9.4/archive.tar.gz" => new HttpResponseMessage(HttpStatusCode.Found)
                        {
                            Headers = { Location = new Uri("https://objects.githubusercontent.com/github-production-release-asset/archive.tar.gz") },
                        },
                        "https://objects.githubusercontent.com/github-production-release-asset/archive.tar.gz" => new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(archiveBytes),
                        },
                        _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                    };
                });
                using var httpClient = new HttpClient(handler);
                var tracker = new IdleTracker(clock);
                var drain = new NodeDrain(clock, tracker, () => { });
                using var prodUpdater = new NodeUpdateService(
                    prodScratch.Paths,
                    settings,
                    drain,
                    tracker,
                    new NodeUpdateEnvironment(
                        InstalledVersion: "0.9.1",
                        TargetRid: rid,
                        InstallKind: "standalone-tarball",
                        IsStandalone: true,
                        InstallDirectory: prodScratch.InstallDir,
                        FeedUrl: UpdateTrustAnchors.DefaultNodeFeedUrl,
                        TrustAnchors: [prodSigned.RootAnchor],
                        AllowLoopbackHttpFeed: false),
                    time: clock,
                    httpClient: httpClient,
                    restartVerifier: new StubRestartVerifier(healthy: true));

                var prodApply = await prodUpdater.ApplyRemoteUpdateAsync("0.9.4");
                Assert.Equal(202, prodApply.HttpStatus);

                var hopMinnexDl = Assert.Single(recordedHops, h => h.Uri == "https://minnex.app/updates/node/download/0.9.4/archive.tar.gz");
                Assert.Equal("0.9.1", hopMinnexDl.Headers["x-minnex-from-version"]);
                Assert.Equal($"{rid}:standalone", hopMinnexDl.Headers["x-minnex-target"]);

                var hopGithub = Assert.Single(recordedHops, h => h.Uri.StartsWith("https://github.com/", StringComparison.Ordinal));
                Assert.Empty(hopGithub.Headers);

                var hopObjectsCdn = Assert.Single(recordedHops, h => h.Uri.StartsWith("https://objects.githubusercontent.com/", StringComparison.Ordinal));
                Assert.Empty(hopObjectsCdn.Headers);
            }
        }
        finally
        {
            await edgeApp.StopAsync();
            await cdnApp.StopAsync();
        }
    }

    sealed class ScriptedHttpsUpdateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    sealed class BlockingLocalEngine(TaskCompletionSource entered, TaskCompletionSource release) : Pool.ILibraryAnalysisEngine
    {
        public IReadOnlyList<Broker.ModelUsed> ModelsForStages(IReadOnlyList<string> stages) =>
            Pool.LibraryAnalyzeContract.CatalogModelsForStages(stages);

        public async Task<Pool.LibraryAnalyzeResponse> AnalyzeAsync(Pool.LibraryAnalyzeRequest request, string nodeId, CancellationToken ct)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            var results = request.Items.Select((item, idx) =>
                new Pool.LibraryAnalyzeItemResult(item.Id, TestStageOutputs.BuildOutputsForStages(request.Stages, idx))).ToArray();
            return new Pool.LibraryAnalyzeResponse(results, ModelsForStages(request.Stages), nodeId, "cpu");
        }
    }
}
