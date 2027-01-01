using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Crypto;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Transports;
using Microsoft.Extensions.DependencyInjection;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// End-to-end tests for hybrid post-quantum LAN pairing (<c>minnex-pair-v2</c>: SPAKE2 P-256 + ML-KEM-768),
/// live Node 24 &lt;-&gt; C# .NET 10 HTTPS handshake interop, 5-attempt lockout on invalid <c>mlkem768Ek</c>,
/// protocol mismatch defense, and factual TLS 1.3 group visibility in <c>GET /v1/network/status</c>.
/// </summary>
public class HybridPairingV2AndTlsTests
{
    sealed class ScratchHost : IAsyncDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mxn-pairv2-").FullName;
        public NodePaths Paths { get; }

        public ScratchHost()
        {
            Paths = new NodePaths(
                Path.Combine(Root, "data"), Path.Combine(Root, "cache"), Path.Combine(Root, "logs"),
                Path.Combine(Root, "state"), Path.Combine(Root, "apps"));
            Paths.EnsureCreated();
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
    public void Spake2_v2_hybrid_roundtrip_and_tamper_resistance()
    {
        var certSha = Convert.ToHexStringLower(SHA256.HashData("leaf-cert"u8));
        var otherCertSha = Convert.ToHexStringLower(SHA256.HashData("other-cert"u8));
        const string code = "ABCD-2345";

        using var client = Spake2.StartClientV2(code, backend: PqcBackend.ManagedFallback);
        using var server = Spake2.RespondServerV2(code, client.PublicShareA, client.MlKem768Ek, certSha);
        using var finished = Spake2.FinishClientV2(client, server.PublicShareB, server.MlKem768Ct, certSha);

        Assert.True(Spake2.VerifyConfirmation(server.ExpectedClientConfirmation, finished.ClientConfirmation));
        Assert.True(Spake2.VerifyConfirmation(finished.ExpectedServerConfirmation, server.ServerConfirmation));
        Assert.Equal(server.SealKey, finished.SealKey);

        var sealedToken = Spake2.SealPairingV2Secret(server.SealKey, "hs_test_1", certSha, "tok-secret-v2");
        Assert.Equal("tok-secret-v2", Spake2.OpenPairingV2Secret(finished.SealKey, "hs_test_1", certSha, sealedToken));

        // Wrong session, wrong cert pin, or tampered tag must fail closed.
        Assert.ThrowsAny<CryptographicException>(() => Spake2.OpenPairingV2Secret(finished.SealKey, "hs_other", certSha, sealedToken));
        Assert.ThrowsAny<CryptographicException>(() => Spake2.OpenPairingV2Secret(finished.SealKey, "hs_test_1", otherCertSha, sealedToken));
        var bytes = Convert.FromBase64String(sealedToken);
        bytes[^1] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() => Spake2.OpenPairingV2Secret(finished.SealKey, "hs_test_1", certSha, Convert.ToBase64String(bytes)));

        // Wrong pairing code fails mutual confirmation.
        using var wrongClient = Spake2.StartClientV2("WXYZ-9999");
        using var wrongFinished = Spake2.FinishClientV2(wrongClient, server.PublicShareB, server.MlKem768Ct, certSha);
        Assert.False(Spake2.VerifyConfirmation(server.ExpectedClientConfirmation, wrongFinished.ClientConfirmation));
    }

    [Fact]
    public async Task Live_node24_client_completes_minnex_pair_v2_handshake_over_https_against_dotnet_gateway()
    {
        await using var scratch = new ScratchHost();
        var settings = NodeSettings.Load(scratch.Paths.Data) with
        {
            Network = new NetworkSettings(Enabled: true, BindAddress: "127.0.0.1", RequireHttps: true),
        };
        settings.Save(scratch.Paths.Data);

        var transport = new LoopbackTokenTransport(scratch.Paths.State);
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            settings,
            mdnsPacketSink: _ => { },
            tailscale: NoTailscale.Instance,
            defaultComputerName: () => "PQC Gateway Host");
        await host.StartAsync();

        var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
        var session = await gateway.OpenPairingWindowAsync();
        var port = gateway.ListeningPort!.Value;
        var expectedCertSha = gateway.ServerCertSha256!;

        // Execute the exact @tjalve/minnex-desktop minnex-pair-v2 client algorithm in a live Node 24 subprocess
        // against the live .NET 10 Kestrel HTTPS gateway!
        const string nodeScript = """
            const crypto = require('node:crypto');
            const https = require('node:https');

            const port = Number(process.argv[1]);
            const pairingCode = process.argv[2];
            const expectedCertSha = process.argv[3];

            const P = 0xffffffff00000001000000000000000000000000ffffffffffffffffffffffffn;
            const A = P - 3n;
            const B = 0x5ac635d8aa3a93e7b3ebbd55769886bc651d06b0cc53b0f63bce3c3e27d2604bn;
            const N = 0xffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551n;
            const SQRT_EXP = (P + 1n) >> 2n;
            const INF = { x: 0n, y: 0n, inf: true };
            const G = {
              x: 0x6b17d1f2e12c4247f8bce6e563a440f277037d812deb33a0f4a13945d898c296n,
              y: 0x4fe342e2fe1a7f9b8ee7eb4a7c0f9e162bce33576b315ececbb6406837bf51f5n,
              inf: false,
            };
            const modP = v => { const r = v % P; return r < 0n ? r + P : r; };
            const modPow = (b, e, m) => { let r = 1n, x = ((b % m) + m) % m, k = e; while (k > 0n) { if (k & 1n) r = (r * x) % m; x = (x * x) % m; k >>= 1n; } return r; };
            const modInvP = v => modPow(modP(v), P - 2n, P);
            const toBI = buf => { let v = 0n; for (const b of buf) v = (v << 8n) | BigInt(b); return v; };
            const fromBI = (v, len) => { const o = Buffer.alloc(len); let x = v; for (let i = len - 1; i >= 0; i--) { o[i] = Number(x & 0xffn); x >>= 8n; } return o; };
            const decomp = hex => {
              const b = Buffer.from(hex, 'hex');
              const x = toBI(b.subarray(1, 33));
              const rhs = modP(modPow(x, 3n, P) + A * x + B);
              let y = modPow(rhs, SQRT_EXP, P);
              if (((y & 1n) === 1n) !== (b[0] === 0x03)) y = P - y;
              return { x, y, inf: false };
            };
            const M = decomp('02886e2f97ace46e55ba9dd7242579f2993b64e16ef3dcab95afd497333d8fa12f');
            const Npt = decomp('03d8bbd6c639c62937b04d997f38c3770719c629d7014d49a24b4f98baa1292b49');
            const neg = p => p.inf ? p : { x: p.x, y: modP(P - p.y), inf: false };
            const dbl = p => {
              if (p.inf || p.y === 0n) return INF;
              const s = modP((3n * p.x * p.x + A) * modInvP(2n * p.y));
              const xr = modP(s * s - 2n * p.x);
              return { x: xr, y: modP(s * (p.x - xr) - p.y), inf: false };
            };
            const add = (l, r) => {
              if (l.inf) return r;
              if (r.inf) return l;
              if (l.x === r.x) return l.y === r.y ? dbl(l) : INF;
              const s = modP((r.y - l.y) * modInvP(r.x - l.x));
              const xr = modP(s * s - l.x - r.x);
              return { x: xr, y: modP(s * (l.x - xr) - l.y), inf: false };
            };
            const mul = (pt, k) => { let r = INF, a = pt, e = ((k % N) + N) % N; while (e > 0n) { if (e & 1n) r = add(r, a); a = dbl(a); e >>= 1n; } return r; };
            const encPt = pt => Buffer.concat([Buffer.from([0x04]), fromBI(pt.x, 32), fromBI(pt.y, 32)]);
            const decPt = buf => ({ x: toBI(buf.subarray(1, 33)), y: toBI(buf.subarray(33, 65)), inf: false });
            const buildT = (...parts) => {
              const total = parts.reduce((n, p) => n + 8 + p.length, 0);
              const out = Buffer.alloc(total);
              let off = 0;
              for (const p of parts) { out.writeBigUInt64LE(BigInt(p.length), off); off += 8; p.copy(out, off); off += p.length; }
              return out;
            };

            function reqJson(method, path, body, headers = {}) {
              return new Promise((resolve, reject) => {
                const payload = body ? Buffer.from(JSON.stringify(body), 'utf8') : null;
                const req = https.request({
                  hostname: '127.0.0.1',
                  port,
                  path,
                  method,
                  rejectUnauthorized: false,
                  headers: {
                    ...(payload ? { 'Content-Type': 'application/json', 'Content-Length': payload.length } : {}),
                    ...headers,
                  },
                }, res => {
                  const chunks = [];
                  res.on('data', c => chunks.push(c));
                  res.on('end', () => {
                    const text = Buffer.concat(chunks).toString('utf8');
                    resolve({ status: res.statusCode, json: JSON.parse(text) });
                  });
                });
                req.on('error', reject);
                if (payload) req.write(payload);
                req.end();
              });
            }

            (async () => {
              // 1. GET /pair/info
              const info = await reqJson('GET', '/pair/info');
              if (info.status !== 200) throw new Error('pair/info failed: ' + info.status);
              if (!Array.isArray(info.json.supportedPairingProtocols) ||
                  info.json.supportedPairingProtocols[0] !== 'minnex-pair-v2' ||
                  info.json.supportedPairingProtocols[1] !== 'minnex-pair-v1') {
                throw new Error('unexpected supportedPairingProtocols: ' + JSON.stringify(info.json.supportedPairingProtocols));
              }
              if (info.json.tlsCertSha256 !== expectedCertSha) {
                throw new Error('tlsCertSha256 mismatch on /pair/info');
              }

              // 2. Start hybrid minnex-pair-v2
              const norm = pairingCode.replace(/[-\s]/g, '').toUpperCase();
              const w = (toBI(crypto.createHash('sha256').update('minnex-spake2-v1:' + norm, 'utf8').digest()) % (N - 1n)) + 1n;
              const x = (toBI(crypto.randomBytes(32)) % (N - 1n)) + 1n;
              const pA = encPt(add(mul(G, x), mul(M, w)));
              const kem = crypto.generateKeyPairSync('ml-kem-768');
              const ekSpki = kem.publicKey.export({ type: 'spki', format: 'der' });
              const mlkem768Ek = ekSpki.subarray(22);

              const start = await reqJson('POST', '/pair/start', {
                protocol: 'minnex-pair-v2',
                pA: pA.toString('base64'),
                mlkem768Ek: mlkem768Ek.toString('base64'),
                deviceLabel: 'Node 24 Desktop',
                deviceKind: 'desktop',
              });
              if (start.status !== 200) throw new Error('pair/start failed: ' + JSON.stringify(start));
              if (start.json.protocol !== 'minnex-pair-v2') throw new Error('server downgraded protocol');
              if (start.json.tlsCertSha256 !== expectedCertSha) throw new Error('cert pin mismatch on /pair/start');

              const pB = Buffer.from(start.json.pB, 'base64');
              const mlkem768Ct = Buffer.from(start.json.mlkem768Ct, 'base64');
              const kPt = mul(add(decPt(pB), neg(mul(Npt, w))), x);
              const kBytes = encPt(kPt);
              const wBytes = fromBI(w, 32);
              const mlkem768Ss = crypto.decapsulate(kem.privateKey, mlkem768Ct);

              const idA = Buffer.from('minnex-client', 'utf8');
              const idB = Buffer.from('minnex-node', 'utf8');
              const spake2Ke = crypto.createHash('sha256').update(buildT(idA, idB, pA, pB, kBytes, wBytes)).digest().subarray(0, 16);
              const transcriptV2 = buildT(
                Buffer.from('minnex-pair-v2', 'ascii'),
                idA, idB, pA, pB, kBytes, wBytes,
                mlkem768Ek, mlkem768Ct, Buffer.from(expectedCertSha, 'ascii')
              );
              const salt = crypto.createHash('sha256').update(transcriptV2).digest();
              const ikm = Buffer.concat([spake2Ke, mlkem768Ss]);
              const kcA = Buffer.from(crypto.hkdfSync('sha256', ikm, salt, Buffer.from('minnex-pair-v2-confirm-client', 'ascii'), 32));
              const kcB = Buffer.from(crypto.hkdfSync('sha256', ikm, salt, Buffer.from('minnex-pair-v2-confirm-server', 'ascii'), 32));
              const sealKey = Buffer.from(crypto.hkdfSync('sha256', ikm, salt, Buffer.from('minnex-pair-v2-seal-key', 'ascii'), 32));
              const cA = crypto.createHmac('sha256', kcA).update(transcriptV2).digest();
              const expectedCB = crypto.createHmac('sha256', kcB).update(transcriptV2).digest();

              // 3. POST /pair/finish
              const finish = await reqJson('POST', '/pair/finish', {
                sessionId: start.json.sessionId,
                protocol: 'minnex-pair-v2',
                confirmation: cA.toString('base64'),
              });
              if (finish.status !== 200) throw new Error('pair/finish failed: ' + JSON.stringify(finish));
              if (finish.json.protocol !== 'minnex-pair-v2') throw new Error('finish protocol mismatch');
              const actualCB = Buffer.from(finish.json.confirmation, 'base64');
              if (!crypto.timingSafeEqual(expectedCB, actualCB)) throw new Error('server confirmation cB mismatch');

              // 4. Unseal AES-256-GCM bearer token with v2 AAD
              const rawSealed = Buffer.from(finish.json.sealedToken, 'base64');
              const nonce = rawSealed.subarray(0, 12);
              const tag = rawSealed.subarray(rawSealed.length - 16);
              const ct = rawSealed.subarray(12, rawSealed.length - 16);
              const aad = buildT(
                Buffer.from('minnex-pair-seal-v2', 'ascii'),
                Buffer.from(start.json.sessionId, 'utf8'),
                Buffer.from(expectedCertSha, 'ascii')
              );
              const decipher = crypto.createDecipheriv('aes-256-gcm', sealKey, nonce, { authTagLength: 16 });
              decipher.setAAD(aad);
              decipher.setAuthTag(tag);
              const token = Buffer.concat([decipher.update(ct), decipher.final()]).toString('utf8');

              // 5. Prove the unsealed bearer token authenticates GET /node/v1/status over HTTPS!
              const status = await reqJson('GET', '/node/v1/status', null, { Authorization: 'Bearer ' + token });
              if (status.status !== 200) throw new Error('/node/v1/status failed: ' + status.status);

              process.stdout.write(JSON.stringify({
                ok: true,
                protocol: finish.json.protocol,
                deviceLabel: finish.json.device.label,
                deviceKind: finish.json.device.kind,
                hasNodeHardware: Boolean(status.json.node),
              }));
            })().catch(err => {
              console.error(err.stack || String(err));
              process.exit(1);
            });
            """;

        var utf8 = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var psi = new ProcessStartInfo("node", ["-e", nodeScript, port.ToString(), session.Code, expectedCertSha])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        Assert.True(proc.WaitForExit(30_000), "Node 24 pairing client timed out.");
        Assert.True(proc.ExitCode == 0, $"Node 24 pairing v2 failed (exit {proc.ExitCode}): {stderr}");

        using var outDoc = JsonDocument.Parse(stdout);
        Assert.True(outDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("minnex-pair-v2", outDoc.RootElement.GetProperty("protocol").GetString());
        Assert.Equal("Node 24 Desktop", outDoc.RootElement.GetProperty("deviceLabel").GetString());
        Assert.Equal("desktop", outDoc.RootElement.GetProperty("deviceKind").GetString());
        Assert.True(outDoc.RootElement.GetProperty("hasNodeHardware").GetBoolean());

        // Verify local GET /v1/network/status reports factual TLS & pairing visibility fields after live HTTPS traffic!
        using var localClient = new HttpClient { BaseAddress = new Uri(transport.Started(host).Url!) };
        localClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", transport.Token);
        var netStatus = await localClient.GetFromJsonAsync<JsonObject>("/v1/network/status");
        Assert.NotNull(netStatus);
        Assert.Equal("minnex-pair-v2", (string?)netStatus["pairingProtocol"]);
        Assert.False(string.IsNullOrEmpty((string?)netStatus["tlsProtocol"]));
        Assert.False(string.IsNullOrEmpty((string?)netStatus["tlsKeyExchangeGroup"]));

        await host.StopAsync();
    }

    [Fact]
    public async Task Invalid_mlkem768_ek_counts_toward_5_attempt_lockout_and_protocol_mismatch_is_rejected()
    {
        await using var scratch = new ScratchHost();
        var settings = NodeSettings.Load(scratch.Paths.Data) with
        {
            Network = new NetworkSettings(Enabled: true, BindAddress: "127.0.0.1", RequireHttps: true),
        };
        settings.Save(scratch.Paths.Data);

        var transport = new LoopbackTokenTransport(scratch.Paths.State);
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            settings,
            mdnsPacketSink: _ => { },
            tailscale: NoTailscale.Instance,
            defaultComputerName: () => "Lockout Host");
        await host.StartAsync();

        var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
        var window = await gateway.OpenPairingWindowAsync();
        var port = gateway.ListeningPort!.Value;
        using var gwClient = CreateGatewayHttpsClient();

        using var validClient = Spake2.StartClientV2(window.Code);
        var validPa = Convert.ToBase64String(validClient.PublicShareA);

        // Craft an invalid 1184-byte ML-KEM-768 ek with coefficient 0 == 3329 (>= q).
        var badModulusEk = validClient.MlKem768Ek.ToArray();
        badModulusEk[0] = 0x01;
        badModulusEk[1] = (byte)((badModulusEk[1] & 0xF0) | 0x0D);

        // 4 invalid mlkem768Ek attempts -> 400 invalid_mlkem768 each, decrementing remainingAttempts.
        string[] badEks =
        [
            "not-valid-base64!!!",
            Convert.ToBase64String(new byte[100]),
            Convert.ToBase64String(badModulusEk),
            Convert.ToBase64String(badModulusEk),
        ];
        for (var i = 0; i < badEks.Length; i++)
        {
            var resp = await gwClient.PostAsJsonAsync($"https://127.0.0.1:{port}/pair/start", new
            {
                protocol = Spake2.PairingProtocolV2,
                pA = validPa,
                mlkem768Ek = badEks[i],
                deviceLabel = "Bad Client",
                deviceKind = "desktop",
            });
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            var body = await resp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("invalid_mlkem768", (string?)body?["error"]?["code"]);
            Assert.Equal(PairingManager.MaxWrongAttempts - (i + 1), gateway.Pairing.GetStatus().RemainingAttempts);
        }

        // 5th invalid mlkem768Ek locks out the pairing window immediately (429 pairing_locked).
        var fifth = await gwClient.PostAsJsonAsync($"https://127.0.0.1:{port}/pair/start", new
        {
            protocol = Spake2.PairingProtocolV2,
            pA = validPa,
            mlkem768Ek = Convert.ToBase64String(badModulusEk),
            deviceLabel = "Bad Client",
            deviceKind = "desktop",
        });
        Assert.Equal(HttpStatusCode.TooManyRequests, fifth.StatusCode);
        var fifthBody = await fifth.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("pairing_locked", (string?)fifthBody?["error"]?["code"]);
        Assert.False(gateway.Pairing.GetStatus().Active);

        // Reopen window and prove protocol downgrade on /pair/finish is rejected!
        var window2 = await gateway.OpenPairingWindowAsync();
        using var c2 = Spake2.StartClientV2(window2.Code);
        var startResp = await gwClient.PostAsJsonAsync($"https://127.0.0.1:{port}/pair/start", new
        {
            protocol = Spake2.PairingProtocolV2,
            pA = Convert.ToBase64String(c2.PublicShareA),
            mlkem768Ek = Convert.ToBase64String(c2.MlKem768Ek),
            deviceLabel = "Downgrade Tester",
            deviceKind = "desktop",
        });
        Assert.Equal(HttpStatusCode.OK, startResp.StatusCode);
        var startObj = await startResp.Content.ReadFromJsonAsync<JsonObject>();
        var sid = (string)startObj!["sessionId"]!;
        var downgradeFinish = await gwClient.PostAsJsonAsync($"https://127.0.0.1:{port}/pair/finish", new
        {
            sessionId = sid,
            protocol = Spake2.PairingProtocolV1,
            confirmation = Convert.ToBase64String(new byte[32]),
        });
        Assert.Equal(HttpStatusCode.BadRequest, downgradeFinish.StatusCode);
        var dfBody = await downgradeFinish.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("protocol_mismatch", (string?)dfBody?["error"]?["code"]);

        await host.StopAsync();
    }

    [Fact]
    public void Tls_visibility_reports_factual_protocol_and_key_exchange_group_per_platform()
    {
        var stopped = TlsDefaults.DescribeGatewayTls(isListening: false);
        Assert.Null(stopped.TlsProtocol);
        Assert.Null(stopped.TlsKeyExchangeGroup);
        Assert.False(stopped.PostQuantumTlsActive);

        var linuxPq = TlsDefaults.DescribeGatewayTls(isListening: true, SslProtocols.Tls13, isMacOs: false, osSupportsMlKem: true);
        Assert.Equal("TLSv1.3", linuxPq.TlsProtocol);
        Assert.Equal("X25519MLKEM768", linuxPq.TlsKeyExchangeGroup);
        Assert.True(linuxPq.PostQuantumTlsActive);

        var linuxClassical = TlsDefaults.DescribeGatewayTls(isListening: true, SslProtocols.Tls13, isMacOs: false, osSupportsMlKem: false);
        Assert.Equal("TLSv1.3", linuxClassical.TlsProtocol);
        Assert.Equal("X25519", linuxClassical.TlsKeyExchangeGroup);
        Assert.False(linuxClassical.PostQuantumTlsActive);

        var macSecureTransport = TlsDefaults.DescribeGatewayTls(isListening: true, SslProtocols.Tls12, isMacOs: true, osSupportsMlKem: false);
        Assert.Equal("TLSv1.2", macSecureTransport.TlsProtocol);
        Assert.Equal("ECDHE", macSecureTransport.TlsKeyExchangeGroup);
        Assert.False(macSecureTransport.PostQuantumTlsActive);
    }

    [Fact]
    public async Task Node_to_node_pool_pairing_negotiates_minnex_pair_v2_between_two_live_hosts()
    {
        await using var hostAScratch = new ScratchHost();
        await using var hostBScratch = new ScratchHost();

        var settingsB = NodeSettings.Load(hostBScratch.Paths.Data) with
        {
            Network = new NetworkSettings(Enabled: true, BindAddress: "127.0.0.1", RemoteCompute: true, RequireHttps: true),
        };
        settingsB.Save(hostBScratch.Paths.Data);

        var transportA = new LoopbackTokenTransport(hostAScratch.Paths.State);
        var transportB = new LoopbackTokenTransport(hostBScratch.Paths.State);

        await using var hostA = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            hostAScratch.Paths,
            transportA,
            NodeSettings.Load(hostAScratch.Paths.Data),
            mdnsPacketSink: _ => { },
            tailscale: NoTailscale.Instance,
            defaultComputerName: () => "Client Node A");

        await using var hostB = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            hostBScratch.Paths,
            transportB,
            settingsB,
            mdnsPacketSink: _ => { },
            tailscale: NoTailscale.Instance,
            defaultComputerName: () => "Server Node B");

        await hostA.StartAsync();
        await hostB.StartAsync();

        var gwB = hostB.Services.GetRequiredService<NetworkGatewayService>();
        var session = await gwB.OpenPairingWindowAsync();

        using var clientA = new HttpClient { BaseAddress = new Uri(transportA.Started(hostA).Url!) };
        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", transportA.Token);

        var pairResp = await clientA.PostAsJsonAsync("/v1/pool/pair", new
        {
            pairUrl = $"https://127.0.0.1:{gwB.ListeningPort}/pair?code={session.Code}",
            name = "Server Node B",
        });
        var pairBody = await pairResp.Content.ReadAsStringAsync();
        Assert.True(pairResp.IsSuccessStatusCode, $"Node-to-node pairing failed ({pairResp.StatusCode}): {pairBody}");

        var pairedDevicesOnB = gwB.StateStore.ListDevices();
        Assert.Contains(pairedDevicesOnB, d => d.Kind == "node" && d.Label == "Client Node A");

        await hostA.StopAsync();
        await hostB.StopAsync();
    }
}
