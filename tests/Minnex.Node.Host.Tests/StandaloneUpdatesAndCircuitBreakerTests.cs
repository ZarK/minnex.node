using System.Diagnostics;
using System.Formats.Tar;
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
        string RevocationsJson);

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
    /// Generates a real hybrid Ed25519 + ML-DSA-65 signed update feed + cert + revocation ledger
    /// using Node 24 native <c>node:crypto</c> and the exact RFC 8785 JCS domain-separated format of
    /// <c>@tjalve/minnex-desktop</c> (<c>update-crypto.ts</c>).
    /// </summary>
    static SignedTestBundle SignFeedWithNode24(object unsignedFeedPayload, object[]? revokedEntries = null, int revSequence = 1, string certNotBefore = "2027-01-01T00:00:00Z", string certNotAfter = "2027-12-31T23:59:59Z")
    {
        var inputJson = JsonSerializer.Serialize(new
        {
            feedBase = unsignedFeedPayload,
            revokedEntries = revokedEntries ?? [],
            revSequence,
            certNotBefore,
            certNotAfter,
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

            const rootEd = crypto.generateKeyPairSync('ed25519');
            const rootDsa = crypto.generateKeyPairSync('ml-dsa-65');
            const relEd = crypto.generateKeyPairSync('ed25519');
            const relDsa = crypto.generateKeyPairSync('ml-dsa-65');

            const certUnsigned = {
              format: 'minnex.signing-cert/1',
              keyId: 'release-2027-v1',
              issuerRootKeyId: 'root-2027-v1',
              purpose: 'update-feed-signing',
              notBefore: input.certNotBefore,
              notAfter: input.certNotAfter,
              publicKeys: {
                ed25519SpkiBase64: relEd.publicKey.export({ type: 'spki', format: 'der' }).toString('base64'),
                mldsa65SpkiBase64: relDsa.publicKey.export({ type: 'spki', format: 'der' }).toString('base64'),
              },
            };
            const signingCert = {
              ...certUnsigned,
              signatures: signDoc('minnex.signing-cert/1', certUnsigned, rootEd.privateKey, rootDsa.privateKey),
            };

            const revUnsigned = {
              format: 'minnex.key-revocation/1',
              issuerRootKeyId: 'root-2027-v1',
              sequence: input.revSequence,
              publishedAt: '2027-01-10T00:00:00Z',
              revokedKeys: input.revokedEntries,
            };
            const revocations = {
              ...revUnsigned,
              signatures: signDoc('minnex.key-revocation/1', revUnsigned, rootEd.privateKey, rootDsa.privateKey),
            };

            const feedUnsigned = { ...input.feedBase, signingCert };
            const feed = {
              ...feedUnsigned,
              signatures: signDoc('minnex.update-feed/1', feedUnsigned, relEd.privateKey, relDsa.privateKey),
            };

            process.stdout.write(JSON.stringify({
              rootEdSpkiB64: rootEd.publicKey.export({ type: 'spki', format: 'der' }).toString('base64'),
              rootDsaSpkiB64: rootDsa.publicKey.export({ type: 'spki', format: 'der' }).toString('base64'),
              feedJson: JSON.stringify(feed),
              revocationsJson: JSON.stringify(revocations),
            }));
            """;

        var outJson = RunNodeScript(signerJs, inputJson);
        using var doc = JsonDocument.Parse(outJson);
        var root = doc.RootElement;
        var anchor = new ColdRootTrustAnchor(
            KeyId: "root-2027-v1",
            Ed25519SpkiBase64: root.GetProperty("rootEdSpkiB64").GetString()!,
            MlDsa65SpkiBase64: root.GetProperty("rootDsaSpkiB64").GetString()!,
            NotBefore: DateTimeOffset.Parse("2027-01-01T00:00:00Z"),
            NotAfter: DateTimeOffset.Parse("2037-01-01T00:00:00Z"),
            Provisioned: true);
        return new SignedTestBundle(
            anchor,
            root.GetProperty("feedJson").GetString()!,
            root.GetProperty("revocationsJson").GetString()!);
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
            PqcBackend: PqcBackend.ManagedFallback));
        Assert.True(managedOk.Ok, managedOk.Reason);
        Assert.Equal("0.9.4", managedOk.Value!.Feed.Latest.Version);

        if (PqcProvider.IsAppleCryptoKitAvailable)
        {
            var appleOk = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(
                ExpectedApp: "node",
                TrustAnchors: [bundle.RootAnchor],
                RevocationsJson: bundle.RevocationsJson,
                PqcBackend: PqcBackend.AppleCryptoKit));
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
            ExpectedApp: "node", TrustAnchors: [unprovisionedAnchor]));
        Assert.False(unprov.Ok);
        Assert.Equal("unprovisioned_root_key", unprov.Code);

        // Compiled root-2027-v1 anchor rejects feeds signed by a different test root key.
        var wrongRoot = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(ExpectedApp: "node"));
        Assert.False(wrongRoot.Ok);
        Assert.Equal("cert_ed25519_verification_failed", wrongRoot.Code);

        // Wrong expected app fails closed.
        var wrongApp = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(
            ExpectedApp: "photos", TrustAnchors: [bundle.RootAnchor]));
        Assert.False(wrongApp.Ok);
        Assert.Equal("feed_app_mismatch", wrongApp.Code);

        // Feed sequence rollback fails closed.
        var rollbackFeed = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(
            ExpectedApp: "node", TrustAnchors: [bundle.RootAnchor], MinFeedSequence: 6));
        Assert.False(rollbackFeed.Ok);
        Assert.Equal("feed_sequence_rollback", rollbackFeed.Code);

        // Revocation sequence rollback fails closed.
        var rollbackRev = UpdateFeedVerifier.VerifyFeed(bundle.FeedJson, new VerifyFeedOptions(
            ExpectedApp: "node", TrustAnchors: [bundle.RootAnchor], RevocationsJson: bundle.RevocationsJson, MinRevocationSequence: 3));
        Assert.False(rollbackRev.Ok);
        Assert.Equal("revocation_sequence_rollback", rollbackRev.Code);

        // Tampering ONLY ed25519 signature (leaving mldsa65 intact) fails closed.
        var edTamperedObj = JsonNode.Parse(bundle.FeedJson)!.AsObject();
        var edBytes = Convert.FromBase64String(edTamperedObj["signatures"]!["ed25519"]!.GetValue<string>());
        edBytes[0] ^= 0xFF;
        edTamperedObj["signatures"]!["ed25519"] = Convert.ToBase64String(edBytes);
        var edRes = UpdateFeedVerifier.VerifyFeed(edTamperedObj.ToJsonString(), new VerifyFeedOptions(TrustAnchors: [bundle.RootAnchor]));
        Assert.False(edRes.Ok);
        Assert.Equal("feed_ed25519_verification_failed", edRes.Code);

        // Tampering ONLY mldsa65 signature (leaving ed25519 intact) fails closed.
        var dsaTamperedObj = JsonNode.Parse(bundle.FeedJson)!.AsObject();
        var dsaBytes = Convert.FromBase64String(dsaTamperedObj["signatures"]!["mldsa65"]!.GetValue<string>());
        dsaBytes[12] ^= 0x01;
        dsaTamperedObj["signatures"]!["mldsa65"] = Convert.ToBase64String(dsaBytes);
        var dsaRes = UpdateFeedVerifier.VerifyFeed(dsaTamperedObj.ToJsonString(), new VerifyFeedOptions(TrustAnchors: [bundle.RootAnchor]));
        Assert.False(dsaRes.Ok);
        Assert.Equal("feed_mldsa65_verification_failed", dsaRes.Code);

        // Revoked release key in signed revocations.json fails closed.
        var revokedBundle = SignFeedWithNode24(feedBase, revokedEntries:
        [
            new { keyId = "release-2027-v1", revokedAt = "2027-01-15T00:00:00Z", reason = "key_compromise" },
        ]);
        var revokedRes = UpdateFeedVerifier.VerifyFeed(revokedBundle.FeedJson, new VerifyFeedOptions(
            TrustAnchors: [revokedBundle.RootAnchor], RevocationsJson: revokedBundle.RevocationsJson));
        Assert.False(revokedRes.Ok);
        Assert.Equal("release_key_revoked", revokedRes.Code);

        // Expired signing certificate (publishedAt 2027-02-01 > notAfter 2027-01-20) fails closed.
        var expiredBundle = SignFeedWithNode24(feedBase, certNotBefore: "2027-01-01T00:00:00Z", certNotAfter: "2027-01-20T00:00:00Z");
        var expiredRes = UpdateFeedVerifier.VerifyFeed(expiredBundle.FeedJson, new VerifyFeedOptions(
            TrustAnchors: [expiredBundle.RootAnchor]));
        Assert.False(expiredRes.Ok);
        Assert.Equal("cert_outside_validity_window", expiredRes.Code);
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

        var settings = NodeSettings.Load(scratch.Paths.Data) with
        {
            Network = new NetworkSettings(Enabled: true, BindAddress: "127.0.0.1", RemoteCompute: true, RequireHttps: true),
            Updates = new NodeUpdateSettings(Enabled: true, Channel: "latest", OfflineOnly: false),
        };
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
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            settings,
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

        // Provision one paired desktop device and one paired browser device.
        var (_, desktopToken) = gateway.StateStore.AddDevice("MacBook Pro", "desktop");
        var (_, browserToken) = gateway.StateStore.AddDevice("Safari ReadOnly", "browser");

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

        // 4. POST /node/v1/admin/update rejects browser device token with 403 device_scope_forbidden!
        using (var browserReq = new HttpRequestMessage(HttpMethod.Post, $"https://127.0.0.1:{gwPort}/node/v1/admin/update"))
        {
            browserReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", browserToken);
            browserReq.Content = JsonContent.Create(new { targetVersion = "0.9.4" });
            var browserResp = await gwClient.SendAsync(browserReq);
            Assert.Equal(HttpStatusCode.Forbidden, browserResp.StatusCode);
            var body = await browserResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("device_scope_forbidden", (string?)body?["error"]?["code"]);
        }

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

        var edgeBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        edgeBuilder.Configuration.Sources.Clear();
        edgeBuilder.Logging.ClearProviders();
        edgeBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var edgeApp = edgeBuilder.Build();
        edgeApp.MapGet("/updates/node/minnex-update.json", () => Results.Text(feedJson, "application/json"));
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

        var settings = NodeSettings.Load(scratch.Paths.Data);
        var tracker = new IdleTracker(TimeProvider.System);
        var drain = new NodeDrain(TimeProvider.System, tracker, () => { });

        // 1. OS package install (deb) refuses self-update cleanly and exposes exact apt manualCommand.
        using (var debUpdater = new NodeUpdateService(
            scratch.Paths, settings, drain, tracker,
            new NodeUpdateEnvironment("0.9.1", rid, "deb", true, scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [bundle.RootAnchor], AllowLoopbackHttpFeed: true)))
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

        var edgeBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        edgeBuilder.Configuration.Sources.Clear();
        edgeBuilder.Logging.ClearProviders();
        edgeBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var edgeApp = edgeBuilder.Build();
        edgeApp.MapGet("/updates/node/minnex-update.json", () => Results.Text(feedJson, "application/json"));
        edgeApp.MapGet("/updates/revocations.json", () => Results.Text(revJson, "application/json"));
        edgeApp.MapGet("/updates/node/download/0.9.4/archive.tar.gz", () => Results.Bytes(activeArchive, "application/gzip"));
        await edgeApp.StartAsync();
        var edgeBase = NodeTransports.ListenAddress(edgeApp).TrimEnd('/');

        SignedTestBundle MakeSigned(byte[] payload, int seq) => SignFeedWithNode24(new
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
        });

        var settings = NodeSettings.Load(scratch.Paths.Data);
        var tracker = new IdleTracker(TimeProvider.System);
        var drain = new NodeDrain(TimeProvider.System, tracker, () => { });

        // 1. Path traversal rejected.
        var b1 = MakeSigned(traversalArchive, 1);
        feedJson = b1.FeedJson;
        revJson = b1.RevocationsJson;
        using (var u1 = new NodeUpdateService(
            scratch.Paths, settings, drain, tracker,
            new NodeUpdateEnvironment("0.9.1", rid, "standalone-tarball", true, scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [b1.RootAnchor], AllowLoopbackHttpFeed: true)))
        {
            var r1 = await u1.ApplyRemoteUpdateAsync("0.9.4");
            Assert.Equal(502, r1.HttpStatus);
            Assert.Equal("archive_path_traversal", r1.Code);
            Assert.Equal("0.9.1", File.ReadAllText(Path.Combine(scratch.InstallDir, "version.txt")));
        }

        // 2. Symlink entry rejected.
        activeArchive = symlinkArchive;
        var b2 = MakeSigned(symlinkArchive, 2);
        feedJson = b2.FeedJson;
        revJson = b2.RevocationsJson;
        using (var u2 = new NodeUpdateService(
            scratch.Paths, settings, drain, tracker,
            new NodeUpdateEnvironment("0.9.1", rid, "standalone-tarball", true, scratch.InstallDir,
                FeedUrl: $"{edgeBase}/updates/node/minnex-update.json",
                TrustAnchors: [b2.RootAnchor], AllowLoopbackHttpFeed: true)))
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

        var edgeBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        edgeBuilder.Configuration.Sources.Clear();
        edgeBuilder.Logging.ClearProviders();
        edgeBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var edgeApp = edgeBuilder.Build();
        edgeApp.MapGet("/updates/node/minnex-update.json", () => Results.Text(feedJson, "application/json"));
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

        var tracker = new IdleTracker(TimeProvider.System);
        var drain = new NodeDrain(TimeProvider.System, tracker, () => { });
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
                "mldsa65": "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"
              }
            }
            """;

        var managed = UpdateFeedVerifier.VerifyRevocationList(phase0RevocationsJson, minSequence: 1, pqcBackend: PqcBackend.ManagedFallback);
        Assert.True(managed.Ok, managed.Reason);
        Assert.Equal("root-2027-v1", managed.Value!.IssuerRootKeyId);
        Assert.Equal(1, managed.Value.Sequence);
        Assert.Empty(managed.Value.RevokedKeys);

        if (PqcProvider.IsAppleCryptoKitAvailable)
        {
            var apple = UpdateFeedVerifier.VerifyRevocationList(phase0RevocationsJson, minSequence: 1, pqcBackend: PqcBackend.AppleCryptoKit);
            Assert.True(apple.Ok, apple.Reason);
        }

        if (PqcProvider.IsDotNetMlDsaSupported)
        {
            var native = UpdateFeedVerifier.VerifyRevocationList(phase0RevocationsJson, minSequence: 1, pqcBackend: PqcBackend.DotNetNative);
            Assert.True(native.Ok, native.Reason);
        }

        // Negative tamper check: mutating sequence must fail both signatures against compiled root-2027-v1.
        var tampered = phase0RevocationsJson.Replace("\"sequence\": 1", "\"sequence\": 2", StringComparison.Ordinal);
        var bad = UpdateFeedVerifier.VerifyRevocationList(tampered, minSequence: 1);
        Assert.False(bad.Ok);
    }
}
