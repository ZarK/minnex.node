using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Transports;
using Minnex.Node.Host.Tray;

namespace Minnex.Node.Host.Tests;

public sealed class PairedDevicePersistenceTests
{
    const string TestMdnsHost = "studio-mac.local"; // memex-publish-allow: private-host
    const string TestMdnsMixedHost = "Studio-Mac.local"; // memex-publish-allow: private-host
    const string TestMdnsUpperDotHost = "STUDIO-MAC.LOCAL."; // memex-publish-allow: private-host
    const string TestLanDomainHost = "workstation.home.arpa"; // memex-publish-allow: private-host
    const string TestWorkstationMdns = "workstation.local"; // memex-publish-allow: private-host
    const string TestNodeMdns = "node01.local"; // memex-publish-allow: private-host
    const string TestLocalhostMdns = "localhost.local"; // memex-publish-allow: private-host
    const string TestStudioDomainHost = "studio-host.home.arpa"; // memex-publish-allow: private-host
    const string TestTailscaleDns = "studio.tailnet.ts.net"; // memex-publish-allow: private-host

    sealed class ScratchHost : IAsyncDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mxn-persist-").FullName;
        public NodePaths Paths { get; }

        public ScratchHost()
        {
            Paths = new NodePaths(
                Path.Combine(Root, "data"),
                Path.Combine(Root, "cache"),
                Path.Combine(Root, "logs"),
                Path.Combine(Root, "state"),
                Path.Combine(Root, "apps"));
            Paths.EnsureCreated();
            Directory.CreateDirectory(Path.Combine(Root, "autostart"));
        }

        public AutostartEnvironment Autostart() =>
            new("windows", Path.Combine(Root, "autostart"), Path.Combine(Root, "minnex-node.exe"));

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

    sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    sealed class FakeLaunchedApp : AppOnDemandStarter.ILaunchedApp
    {
        public bool HasExited { get; set; }
        public int? ExitCode { get; set; }
        public int ReleaseCount { get; private set; }
        public void Release() => ReleaseCount++;
    }

    sealed class LocalUpstream : IAsyncDisposable
    {
        readonly WebApplication _app;
        public string Url { get; }
        public string TokenFile { get; }
        public string ExpectedToken { get; set; }
        public int Hits => Volatile.Read(ref _hits);
        public string? LastBody { get; private set; }
        int _hits;

        LocalUpstream(WebApplication app, string url, string tokenFile, string token)
        {
            _app = app;
            Url = url;
            TokenFile = tokenFile;
            ExpectedToken = token;
        }

        public static async Task<LocalUpstream> StartAsync(string tokenFile, string initialToken, Func<HttpContext, int, Task<IResult?>>? onRequest = null)
        {
            await File.WriteAllTextAsync(tokenFile, initialToken);
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();

            LocalUpstream? holder = null;
            app.MapMethods("/{**rest}", ["GET", "POST", "PUT", "PATCH", "DELETE"], async (HttpContext ctx) =>
            {
                var hit = Interlocked.Increment(ref holder!._hits);
                if (ctx.Request.ContentLength > 0)
                {
                    using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                    holder.LastBody = await reader.ReadToEndAsync(ctx.RequestAborted);
                }
                if (onRequest is not null)
                {
                    var custom = await onRequest(ctx, hit);
                    if (custom is not null) return custom;
                }
                var auth = ctx.Request.Headers.Authorization.ToString();
                if (!string.Equals(auth, $"Bearer {holder.ExpectedToken}", StringComparison.Ordinal))
                    return Results.Unauthorized();
                return Results.Json(new { ok = true, hit, body = holder.LastBody });
            });

            await app.StartAsync();
            var url = NodeTransports.ListenAddress(app);
            holder = new LocalUpstream(app, url, tokenFile, initialToken);
            return holder;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    static string WriteAppRecord(
        string appsDir,
        string appId,
        string executable,
        string? url,
        string? tokenFile,
        int? pid = null,
        string? startedAt = null,
        string kind = "app",
        IReadOnlyList<string>? args = null)
    {
        var record = new JsonObject
        {
            ["format"] = "minnex.app/1",
            ["app"] = appId,
            ["name"] = "Minnex Photos",
            ["kind"] = kind,
            ["version"] = "0.9.0",
            ["executable"] = executable,
        };
        if (args is not null)
        {
            var arr = new JsonArray();
            foreach (var a in args) arr.Add(a);
            record["args"] = arr;
        }
        record["running"] = url is null
            ? null
            : new JsonObject
            {
                ["pid"] = pid ?? Environment.ProcessId,
                ["startedAt"] = startedAt ?? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                ["url"] = url,
                ["tokenFile"] = tokenFile,
            };
        var path = Path.Combine(appsDir, $"{appId}.json");
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tmp, record.ToJsonString());
        File.Move(tmp, path, overwrite: true);
        return path;
    }

    static int GetClosedLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // ---- 1. Stable .local mDNS hostname preference + raw IPv4 fallback + TLS SANs -------------------------

    [Theory]
    [InlineData("Studio-Mac", TestMdnsHost)]
    [InlineData(TestMdnsHost, TestMdnsHost)]
    [InlineData(TestMdnsUpperDotHost, TestMdnsHost)]
    [InlineData(TestLanDomainHost, TestWorkstationMdns)]
    [InlineData("node01", TestNodeMdns)]
    public void NormalizeLocalMdnsHost_canonicalizes_valid_host_labels(string raw, string expected)
    {
        Assert.Equal(expected, HostAddresses.NormalizeLocalMdnsHost(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("localhost")]
    [InlineData(TestLocalhostMdns)]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("-leading-dash")]
    [InlineData("trailing-dash-")]
    [InlineData("has space")]
    [InlineData("bad_underscore")]
    public void NormalizeLocalMdnsHost_rejects_loopback_ips_and_invalid_labels(string? raw)
    {
        Assert.Null(HostAddresses.NormalizeLocalMdnsHost(raw));
    }

    [Fact]
    public async Task Tls_leaf_certificate_includes_local_mdns_hostname_in_dns_sans()
    {
        await using var scratch = new ScratchHost();
        var expectedDns = GatewayTlsManager.BuildExpectedDnsNames(TestStudioDomainHost, TestMdnsHost);
        Assert.Contains("localhost", expectedDns);
        Assert.Contains(TestMdnsHost, expectedDns);

        var tlsMgr = new GatewayTlsManager(scratch.Paths.State, tailscale: NoTailscale.Instance);
        var settings = new NetworkSettings(Enabled: true, BindAddress: "127.0.0.1");
        using var material = tlsMgr.Resolve(settings, "Studio Host", [IPAddress.Loopback], localMdnsHost: TestMdnsHost);

        var sanExt = material.ServerCertificate.Extensions["2.5.29.17"] as X509SubjectAlternativeNameExtension;
        Assert.NotNull(sanExt);
        var dnsNames = sanExt!.EnumerateDnsNames().ToArray();
        Assert.Contains(TestMdnsHost, dnsNames, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("localhost", dnsNames, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildPairingAddressOptions_prefers_local_mdns_primary_keeps_ipv4_fallback_and_preserves_tailscale_dns()
    {
        var ethIp = new IPAddress([192, 168, 1, 40]);
        var wifiIp = new IPAddress([192, 168, 1, 41]);
        var tsIp = new IPAddress([100, 64, 10, 20]);

        var candidates = HostAddresses.SelectReachableAddresses(
        [
            new HostAddressCandidate(ethIp, "Ethernet", "Ethernet", NetworkInterfaceType.Ethernet, 0, ""),
            new HostAddressCandidate(wifiIp, "Wi-Fi", "Wi-Fi", NetworkInterfaceType.Wireless80211, 0, ""),
            new HostAddressCandidate(tsIp, "Tailscale", "Tailscale Tunnel", (NetworkInterfaceType)53, 0, ""),
        ]);

        // 1. Standard HTTPS-only LAN + Tailscale: .local is primary (index 0), IPv4s follow as secondary fallbacks, Tailscale DNS uses HTTPS, all use #code= fragment.
        var options = NetworkGatewayService.BuildPairingAddressOptionsForCandidates(
            port: 19989,
            gatewayUrl: $"https://{TestMdnsHost}:19989",
            candidates: candidates,
            includeTailscale: true,
            tailscaleDnsName: TestTailscaleDns,
            landingApp: "photos",
            inviteId: "inv_1111222233334444",
            code: "ABCD-EFGH",
            localMdnsHost: TestMdnsMixedHost);

        Assert.Equal(4, options.Count);
        Assert.Equal(TestMdnsHost, options[0].Address);
        Assert.Equal("lan", options[0].Kind);
        Assert.Equal($"Home network ({TestMdnsHost})", options[0].Label);
        Assert.Equal($"https://{TestMdnsHost}:19989", options[0].GatewayUrl);
        Assert.Equal($"https://{TestMdnsHost}:19989/pair?app=photos&invite=inv_1111222233334444#code=ABCD-EFGH", options[0].PairUrl);
        Assert.Equal($"https://{TestMdnsHost}:19989", options[0].ViewerUrl);
        Assert.Equal($"https://{TestMdnsHost}:19989/pair?app=photos&invite=inv_1111222233334444#code=ABCD-EFGH", options[0].ViewerPairUrl);

        Assert.Equal(ethIp.ToString(), options[1].Address);
        Assert.Equal("lan", options[1].Kind);
        Assert.Equal($"Ethernet ({ethIp})", options[1].Label);
        Assert.Equal($"https://{ethIp}:19989/pair?app=photos&invite=inv_1111222233334444#code=ABCD-EFGH", options[1].ViewerPairUrl);

        Assert.Equal(wifiIp.ToString(), options[2].Address);
        Assert.Equal("lan", options[2].Kind);
        Assert.Equal($"Wi-Fi ({wifiIp})", options[2].Label);

        Assert.Equal(TestTailscaleDns, options[3].Address);
        Assert.Equal("tailscale", options[3].Kind);
        Assert.Equal("Tailscale", options[3].Label);
        Assert.Equal($"https://{TestTailscaleDns}:19989/pair?app=photos&invite=inv_1111222233334444#code=ABCD-EFGH", options[3].ViewerPairUrl);

        // 2. Single LAN candidate always uses HTTPS and #code= fragment.
        var httpsOnly = NetworkGatewayService.BuildPairingAddressOptionsForCandidates(
            port: 19989,
            gatewayUrl: $"https://{TestMdnsHost}:19989",
            candidates: [candidates[0]],
            includeTailscale: false,
            code: "ABCD-EFGH",
            localMdnsHost: TestMdnsHost);
        Assert.Equal($"https://{TestMdnsHost}:19989/pair#code=ABCD-EFGH", httpsOnly[0].ViewerPairUrl);
        Assert.Equal(ethIp.ToString(), httpsOnly[1].Address);

        // 3. Negative: Tailscale-only (no LAN candidates) never invents a .local option.
        var tsOnly = NetworkGatewayService.BuildPairingAddressOptionsForCandidates(
            port: 19989,
            gatewayUrl: $"https://{TestTailscaleDns}:19989",
            candidates: [candidates[2]],
            includeTailscale: true,
            tailscaleDnsName: TestTailscaleDns,
            code: "ABCD-EFGH",
            localMdnsHost: TestMdnsHost);
        var only = Assert.Single(tsOnly);
        Assert.Equal(TestTailscaleDns, only.Address);
        Assert.Equal("tailscale", only.Kind);

        // 4. Negative: invalid localMdnsHost falls back cleanly to raw LAN IPv4.
        var invalidMdns = NetworkGatewayService.BuildPairingAddressOptionsForCandidates(
            port: 19989,
            gatewayUrl: $"https://{ethIp}:19989",
            candidates: [candidates[0]],
            includeTailscale: false,
            code: "ABCD-EFGH",
            localMdnsHost: "localhost");
        var lanFallback = Assert.Single(invalidMdns);
        Assert.Equal(ethIp.ToString(), lanFallback.Address);

        // 5. Gateway primary host resolution matrix across wildcard LAN, Tailscale-only, and explicit bind modes.
        Assert.Equal(TestMdnsHost, NetworkGatewayService.ResolveGatewayHost(IPAddress.Any, tailscaleOnly: false, TestTailscaleDns, TestMdnsMixedHost, candidates));
        Assert.Equal(TestTailscaleDns, NetworkGatewayService.ResolveGatewayHost(IPAddress.Any, tailscaleOnly: false, TestTailscaleDns, TestMdnsMixedHost, [candidates[2]]));
        Assert.Equal(TestTailscaleDns, NetworkGatewayService.ResolveGatewayHost(tsIp, tailscaleOnly: true, TestTailscaleDns, TestMdnsMixedHost, candidates));
        Assert.Equal("127.0.0.1", NetworkGatewayService.ResolveGatewayHost(IPAddress.Loopback, tailscaleOnly: false, TestTailscaleDns, TestMdnsMixedHost, candidates));
        Assert.Equal(ethIp.ToString(), NetworkGatewayService.ResolveGatewayHost(ethIp, tailscaleOnly: false, TestTailscaleDns, TestMdnsMixedHost, candidates));
        Assert.Equal(ethIp.ToString(), NetworkGatewayService.ResolveGatewayHost(IPAddress.Any, tailscaleOnly: false, null, null, candidates));
    }

    // ---- 2. Mandatory HTTPS cookie scoping + /pair/session 400-day MaxAge ----------------------------------

    [Fact]
    public async Task Https_cookies_are_strictly_scoped_and_pair_session_persists_400_days()
    {
        await using var scratch = new ScratchHost();
        var tokenFile = Path.Combine(scratch.Paths.State, "photos.token");
        await using var upstream = await LocalUpstream.StartAsync(tokenFile, "local-launch-token");
        WriteAppRecord(scratch.Paths.Apps, "photos", Path.Combine(scratch.Paths.State, "minnex-photos"), upstream.Url, tokenFile);

        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = settings.SecurityPolicy with
        {
            Capabilities = settings.SecurityPolicy.Capabilities with
            {
                ShareApps = new Dictionary<string, Tjalve.Minnex.Storage.Security.ShareAppEntry>(StringComparer.Ordinal)
                {
                    ["photos"] = new(Enabled: true, App: "photos", LibraryId: null, AllowEdits: false, ShareGeneration: 1),
                },
            },
            Transport = settings.SecurityPolicy.Transport with { BindAddress = "127.0.0.1" },
        };
        settings.Save(scratch.Paths.Data);

        await using var gateway = new NetworkGatewayService(
            scratch.Paths, settings, mdnsPacketSink: _ => { }, tailscale: NoTailscale.Instance);
        await gateway.StartIfEnabledAsync();

        var httpsBase = $"https://127.0.0.1:{gateway.ListeningPort}";
        var session = await gateway.OpenPairingWindowAsync(
            TimeSpan.FromMinutes(5),
            approvedGrants: [new Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate(
                Tjalve.Minnex.Storage.Security.GrantTypes.AppView,
                Target: Tjalve.Minnex.Storage.Security.AppGrantTarget.ForApp("photos"))],
            landingApp: "photos");

        var sharedJar = new CookieContainer();
        using var browserHandler = new HttpClientHandler
        {
            CookieContainer = sharedJar,
            UseCookies = true,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        using var browser = new HttpClient(browserHandler);

        // 1. Single-app pair over HTTPS -> sets ONLY Secure minnex_photos_gw with 400-day max-age (NO minnex_gw).
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"{httpsBase}/pair/redeem")
        {
            Content = JsonContent.Create(new { code = session.Code, inviteId = session.InviteId, label = "Phone", deviceKind = "mobile-browser", app = "photos" }),
        })
        {
            req.Headers.Add("Origin", httpsBase);
            using var resp = await browser.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var setCookies = resp.Headers.GetValues("Set-Cookie").ToArray();
            var setCookie = Assert.Single(setCookies, s => s.StartsWith("minnex_photos_gw=", StringComparison.Ordinal));
            Assert.Contains("; secure", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/photos/", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("max-age=34560000", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(setCookies, s => s.StartsWith("minnex_gw=", StringComparison.Ordinal));
        }

        // 2. Authenticated browser reaches /photos/api/ping cleanly.
        using (var httpsResp = await browser.GetAsync($"{httpsBase}/photos/api/ping"))
            Assert.Equal(HttpStatusCode.OK, httpsResp.StatusCode);

        // 3. Retired plaintext cookie name minnex_photos_gw_http is rejected with 401.
        var (_, token) = gateway.StateStore.AddDevice(
            "Isolation Check",
            "browser",
            approvedGrants: [Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppView("photos")]);
        using var rawHandler = new HttpClientHandler
        {
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        using var rawClient = new HttpClient(rawHandler);

        using (var httpCookieOnHttps = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/photos/api/ping"))
        {
            httpCookieOnHttps.Headers.Add("Cookie", $"minnex_photos_gw_http={token}");
            using var resp = await rawClient.SendAsync(httpCookieOnHttps);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // 4. POST /pair/session for single-app grant emits ONLY minnex_photos_gw (no minnex_gw).
        using (var sessionReq = new HttpRequestMessage(HttpMethod.Post, $"{httpsBase}/pair/session")
        {
            Content = JsonContent.Create(new { app = "photos" }),
        })
        {
            sessionReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            sessionReq.Headers.Add("Origin", httpsBase);
            using var resp = await rawClient.SendAsync(sessionReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var setCookies = resp.Headers.GetValues("Set-Cookie").ToArray();
            var setCookie = Assert.Single(setCookies, s => s.StartsWith("minnex_photos_gw=", StringComparison.Ordinal));
            Assert.Contains("; secure", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/photos/", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("max-age=34560000", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(setCookies, s => s.StartsWith("minnex_gw=", StringComparison.Ordinal));
        }

        // 5. Explicit suite-granted device DOES receive both minnex_photos_gw and Path=/ minnex_gw with 400-day max-age.
        var (_, suiteToken) = gateway.StateStore.AddDevice(
            "Suite Tablet",
            "mobile-browser",
            approvedGrants: [Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.SuiteView(includeFutureApps: false, grantedAppsSnapshot: ["photos"])]);
        using (var sessionReq = new HttpRequestMessage(HttpMethod.Post, $"{httpsBase}/pair/session")
        {
            Content = JsonContent.Create(new { app = "photos" }),
        })
        {
            sessionReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", suiteToken);
            sessionReq.Headers.Add("Origin", httpsBase);
            using var resp = await rawClient.SendAsync(sessionReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var setCookies = resp.Headers.GetValues("Set-Cookie").ToArray();
            Assert.Single(setCookies, s => s.StartsWith("minnex_photos_gw=", StringComparison.Ordinal));
            var sharedCookie = Assert.Single(setCookies, s => s.StartsWith("minnex_gw=", StringComparison.Ordinal));
            Assert.Contains("; secure", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=/", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("max-age=34560000", sharedCookie, StringComparison.OrdinalIgnoreCase);
        }
    }

    // ---- 3. Single-flight AppOnDemandStarter + GatewayProxy restart-race retry ----------------------------

    [Fact]
    public async Task AppOnDemandStarter_coalesces_concurrent_starts_skips_live_pids_and_recovers_dead_pids()
    {
        await using var scratch = new ScratchHost();
        var fakeExe = Path.Combine(scratch.Root, "minnex-photos");
        await File.WriteAllTextAsync(fakeExe, "binary");
        var tokenFile = Path.Combine(scratch.Paths.State, "photos.token");
        await File.WriteAllTextAsync(tokenFile, "tok-1");
        WriteAppRecord(scratch.Paths.Apps, "photos", fakeExe, url: null, tokenFile: null);

        var launches = 0;
        var launchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var alivePids = new ConcurrentDictionary<int, byte>();
        FakeLaunchedApp? lastLaunched = null;

        using var starter = new AppOnDemandStarter(
            scratch.Paths.Apps,
            startTimeout: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromMilliseconds(20),
            isProcessAlive: (pid, _) => alivePids.ContainsKey(pid),
            launchProcess: (exe, _) =>
            {
                Interlocked.Increment(ref launches);
                var proc = new FakeLaunchedApp();
                lastLaunched = proc;
                Task.Run(async () =>
                {
                    await launchGate.Task;
                    alivePids[4242] = 0;
                    WriteAppRecord(scratch.Paths.Apps, "photos", exe, "http://127.0.0.1:41234", tokenFile, pid: 4242);
                });
                return proc;
            });

        // 1. 8 concurrent callers spawn exactly one process and all observe true once running.url appears.
        var caller1Cts = new CancellationTokenSource();
        var caller1 = starter.StartAsync("photos", caller1Cts.Token);
        var others = Enumerable.Range(0, 7).Select(_ => starter.StartAsync("photos", CancellationToken.None)).ToArray();

        // Cancelling caller 1 stops caller 1 promptly without aborting the shared launch for the other 7 callers.
        caller1Cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => caller1);

        launchGate.SetResult();
        var results = await Task.WhenAll(others);
        Assert.All(results, Assert.True);
        Assert.Equal(1, Volatile.Read(ref launches));
        Assert.Equal(1, lastLaunched!.ReleaseCount);

        // 2. While PID 4242 is live, StartAsync spawns zero duplicate processes.
        Assert.True(await starter.StartAsync("photos", CancellationToken.None));
        Assert.Equal(1, Volatile.Read(ref launches));

        // 3. When PID 4242 dies leaving a stale running.url on disk, StartAsync launches once and waits for a new live PID.
        alivePids.Clear();
        var restartGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var restartStarter = new AppOnDemandStarter(
            scratch.Paths.Apps,
            startTimeout: TimeSpan.FromSeconds(5),
            pollInterval: TimeSpan.FromMilliseconds(20),
            isProcessAlive: (pid, _) => alivePids.ContainsKey(pid),
            launchProcess: (exe, _) =>
            {
                Interlocked.Increment(ref launches);
                var proc = new FakeLaunchedApp();
                Task.Run(async () =>
                {
                    await restartGate.Task;
                    alivePids[5353] = 0;
                    WriteAppRecord(scratch.Paths.Apps, "photos", exe, "http://127.0.0.1:41235", tokenFile, pid: 5353);
                });
                return proc;
            });

        var restartTask = restartStarter.StartAsync("photos", CancellationToken.None);
        // Must not prematurely return true from the stale dead PID's URL!
        await Task.Delay(80);
        Assert.False(restartTask.IsCompleted);
        restartGate.SetResult();
        Assert.True(await restartTask);
        Assert.Equal(2, Volatile.Read(ref launches));
    }

    [Fact]
    public async Task AppOnDemandStarter_rejects_unsafe_or_missing_executables_and_aborts_on_early_exit_or_timeout()
    {
        await using var scratch = new ScratchHost();
        var launches = 0;

        using var starter = new AppOnDemandStarter(
            scratch.Paths.Apps,
            startTimeout: TimeSpan.FromMilliseconds(250),
            pollInterval: TimeSpan.FromMilliseconds(20),
            isProcessAlive: (_, _) => false,
            launchProcess: (_, _) =>
            {
                Interlocked.Increment(ref launches);
                return new FakeLaunchedApp();
            });

        // Missing app record & reserved "node" id.
        Assert.False(await starter.StartAsync("node"));
        Assert.False(await starter.StartAsync("photos"));

        // Missing binary on disk.
        WriteAppRecord(scratch.Paths.Apps, "photos", Path.Combine(scratch.Root, "missing-bin"), null, null);
        Assert.False(await starter.StartAsync("photos"));

        // Bare runtime executable without args.
        var bareNode = Path.Combine(scratch.Root, "node");
        await File.WriteAllTextAsync(bareNode, "bin");
        WriteAppRecord(scratch.Paths.Apps, "photos", bareNode, null, null, args: null);
        Assert.False(await starter.StartAsync("photos"));

        // Headless tool kind.
        var toolBin = Path.Combine(scratch.Root, "minnex-contacts");
        await File.WriteAllTextAsync(toolBin, "bin");
        WriteAppRecord(scratch.Paths.Apps, "contacts", toolBin, null, null, kind: "tool");
        Assert.False(await starter.StartAsync("contacts"));
        Assert.Equal(0, launches);

        // Early non-zero exit aborts immediately instead of hanging until timeout, logging the exit code.
        var realBin = Path.Combine(scratch.Root, "minnex-photos");
        await File.WriteAllTextAsync(realBin, "bin");
        WriteAppRecord(scratch.Paths.Apps, "photos", realBin, null, null);
        var logs = new List<string>();
        using var crashStarter = new AppOnDemandStarter(
            scratch.Paths.Apps,
            startTimeout: TimeSpan.FromSeconds(10),
            pollInterval: TimeSpan.FromMilliseconds(20),
            isProcessAlive: (_, _) => false,
            launchProcess: (_, _) => new FakeLaunchedApp { HasExited = true, ExitCode = 1 },
            log: logs.Add);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(await crashStarter.StartAsync("photos"));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Expected early exit abort, took {sw.Elapsed}.");
        Assert.Contains(logs, line => line.Contains("exited early with code 1", StringComparison.Ordinal));

        // Timeout bound when launched process stays alive but never writes running.url.
        Assert.False(await starter.StartAsync("photos"));
        Assert.Equal(1, launches);
    }

    [Fact]
    public async Task GatewayProxy_retries_once_on_connection_failure_and_stale_token_401_without_looping()
    {
        await using var scratch = new ScratchHost();
        var fakeExe = Path.Combine(scratch.Root, "minnex-photos");
        await File.WriteAllTextAsync(fakeExe, "bin");
        var tokenFile = Path.Combine(scratch.Paths.State, "photos.token");
        await File.WriteAllTextAsync(tokenFile, "old-token");

        // 1. Dead port in Apps/photos.json -> HttpRequestException -> startAppOnDemand boots live upstream -> retry succeeds with POST body preserved.
        var deadPort = GetClosedLoopbackPort();
        WriteAppRecord(scratch.Paths.Apps, "photos", fakeExe, $"http://127.0.0.1:{deadPort}", tokenFile, pid: 99999999);

        LocalUpstream? booted = null;
        var startCalls = 0;
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", sharedApps: ["photos"], allowEdits: true);
        settings.Save(scratch.Paths.Data);

        await using var gateway = new NetworkGatewayService(
            scratch.Paths,
            settings,
            mdnsPacketSink: _ => { },
            tailscale: NoTailscale.Instance,
            startAppOnDemand: async (appId, _) =>
            {
                Interlocked.Increment(ref startCalls);
                if (booted is null)
                {
                    booted = await LocalUpstream.StartAsync(tokenFile, "fresh-token-1");
                    WriteAppRecord(scratch.Paths.Apps, appId, fakeExe, booted.Url, tokenFile, pid: Environment.ProcessId);
                }
                return true;
            });
        await gateway.StartIfEnabledAsync();

        try
        {
            var (_, deviceToken) = gateway.StateStore.AddDevice(
                "Phone",
                "mobile-browser",
                approvedGrants:
                [
                    Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppView("photos"),
                    Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppEdit("photos"),
                ]);
            var gwBase = $"https://127.0.0.1:{gateway.ListeningPort}";
            using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
            using var client = new HttpClient(handler);

            using (var postReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/photos/api/note")
            {
                Content = new StringContent("{\"hello\":\"world\"}", Encoding.UTF8, "application/json"),
            })
            {
                postReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
                postReq.Headers.Add("Origin", gwBase);
                using var resp = await client.SendAsync(postReq);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var json = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
                Assert.Equal("{\"hello\":\"world\"}", (string?)json["body"]);
            }
            Assert.Equal(1, Volatile.Read(ref startCalls));

            // 2. Stale token 401 restart race: upstream rejects first attempt while tokenFile rotates -> proxy re-reads tokenFile and retries ONCE.
            var rotatedTokenFile = Path.Combine(scratch.Paths.State, "photos-rotated.token");
            await using var rotatingUpstream = await LocalUpstream.StartAsync(
                rotatedTokenFile,
                "rotated-token-v2",
                onRequest: async (_, hit) =>
                {
                    if (hit == 1)
                    {
                        // Simulate the restarted app having just written its fresh token file as attempt 1 hit with the stale token.
                        await File.WriteAllTextAsync(rotatedTokenFile, "rotated-token-v2");
                        return Results.Unauthorized();
                    }
                    return null;
                });
            // Write the stale token before sending request 1.
            await File.WriteAllTextAsync(rotatedTokenFile, "stale-token-v1");
            WriteAppRecord(scratch.Paths.Apps, "photos", fakeExe, rotatingUpstream.Url, rotatedTokenFile, pid: Environment.ProcessId);

            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/api/items"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            }
            Assert.Equal(2, rotatingUpstream.Hits);

            // 3. Negative: genuine upstream 401 with unchanged live record/token is returned directly without retrying.
            var authRejectTokenFile = Path.Combine(scratch.Paths.State, "photos-reject.token");
            await using var rejectingUpstream = await LocalUpstream.StartAsync(
                authRejectTokenFile,
                "same-valid-token",
                onRequest: (_, _) => Task.FromResult<IResult?>(Results.Unauthorized()));
            WriteAppRecord(scratch.Paths.Apps, "photos", fakeExe, rejectingUpstream.Url, authRejectTokenFile, pid: Environment.ProcessId);

            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/api/secret"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
                using var resp = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }
            Assert.Equal(1, rejectingUpstream.Hits);

            // 4. Negative: persistent connection failure is bounded to 1 retry and returns 502 bad_gateway.
            var stillDeadPort = GetClosedLoopbackPort();
            WriteAppRecord(scratch.Paths.Apps, "photos", fakeExe, $"http://127.0.0.1:{stillDeadPort}", tokenFile, pid: 99999999);
            var startCallsBeforeDead = Volatile.Read(ref startCalls);
            using (var deadReq = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/api/dead"))
            {
                deadReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
                using var resp = await client.SendAsync(deadReq);
                Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
                var err = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
                Assert.Equal("bad_gateway", (string?)err["error"]?["code"]);
            }
            Assert.Equal(startCallsBeforeDead + 1, Volatile.Read(ref startCalls));

            // 5. Negative: failed on-demand start returns 503 app_unavailable stating that on-demand startup failed.
            WriteAppRecord(scratch.Paths.Apps, "photos", fakeExe, url: null, tokenFile: null);
            using (var unavailReq = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/api/cold"))
            {
                unavailReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
                using var resp = await client.SendAsync(unavailReq);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
                var err = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
                Assert.Equal("app_unavailable", (string?)err["error"]?["code"]);
                Assert.Contains("could not be started on demand", (string?)err["error"]?["message"], StringComparison.Ordinal);
            }

            // 6. Negative: unreadable local token file fails with 502 bad_gateway rather than forwarding without Authorization to get a misleading 401.
            var lockedTokenFile = Path.Combine(scratch.Paths.State, "photos-locked.token");
            await File.WriteAllTextAsync(lockedTokenFile, "secret-token");
            await using var tokenProtectedUpstream = await LocalUpstream.StartAsync(lockedTokenFile, "secret-token");
            WriteAppRecord(scratch.Paths.Apps, "photos", fakeExe, tokenProtectedUpstream.Url, lockedTokenFile, pid: Environment.ProcessId);
            FileStream? winLock = null;
            try
            {
                if (OperatingSystem.IsWindows())
                    winLock = new FileStream(lockedTokenFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                else
                    File.SetUnixFileMode(lockedTokenFile, UnixFileMode.None);

                using var unreadableReq = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/api/items");
                unreadableReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", deviceToken);
                using var resp = await client.SendAsync(unreadableReq);
                Assert.Equal(HttpStatusCode.BadGateway, resp.StatusCode);
                var err = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
                Assert.Equal("bad_gateway", (string?)err["error"]?["code"]);
                Assert.Contains("launch token", (string?)err["error"]?["message"], StringComparison.OrdinalIgnoreCase);
                Assert.Equal(0, tokenProtectedUpstream.Hits);
            }
            finally
            {
                winLock?.Dispose();
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(lockedTokenFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            if (booted is not null) await booted.DisposeAsync();
        }
    }

    // ---- 4. NetworkStateStore.AuthenticateToken lastActiveAt burst flush -----------------------------------

    [Fact]
    public async Task AuthenticateToken_flushes_lastActiveAt_every_5_seconds_under_continuous_traffic_burst()
    {
        await using var scratch = new ScratchHost();
        var start = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new ManualClock(start);
        var store = new NetworkStateStore(scratch.Paths.State, clock, () => "Box");

        var (device, token) = store.AddDevice("Pocket Phone", "mobile-browser");
        Assert.Equal(start.UtcDateTime, device.LastActiveAt);

        // Traffic every 2 seconds: t+2s and t+4s update in-memory LastActiveAt without flushing to disk yet.
        clock.Advance(TimeSpan.FromSeconds(2));
        var at2 = store.AuthenticateToken(token);
        Assert.Equal(start.UtcDateTime.AddSeconds(2), at2!.LastActiveAt);

        clock.Advance(TimeSpan.FromSeconds(2));
        var at4 = store.AuthenticateToken(token);
        Assert.Equal(start.UtcDateTime.AddSeconds(4), at4!.LastActiveAt);

        var reloadedAt4 = new NetworkStateStore(scratch.Paths.State, clock, () => "Box").ListDevices().Single();
        Assert.Equal(start.UtcDateTime, reloadedAt4.LastActiveAt);

        // At t+6s (only 2s since the last in-memory request, but 6s since lastSavedAt): MUST flush to disk!
        clock.Advance(TimeSpan.FromSeconds(2));
        var at6 = store.AuthenticateToken(token);
        Assert.Equal(start.UtcDateTime.AddSeconds(6), at6!.LastActiveAt);

        var reloadedAt6 = new NetworkStateStore(scratch.Paths.State, clock, () => "Box").ListDevices().Single();
        Assert.Equal(start.UtcDateTime.AddSeconds(6), reloadedAt6.LastActiveAt);

        // Subsequent burst at t+8s, t+10s stays throttled; t+11s (5s after t+6s) flushes again.
        clock.Advance(TimeSpan.FromSeconds(2));
        _ = store.AuthenticateToken(token);
        clock.Advance(TimeSpan.FromSeconds(2));
        _ = store.AuthenticateToken(token);
        Assert.Equal(start.UtcDateTime.AddSeconds(6), new NetworkStateStore(scratch.Paths.State, clock, () => "Box").ListDevices().Single().LastActiveAt);

        clock.Advance(TimeSpan.FromSeconds(1));
        _ = store.AuthenticateToken(token);
        Assert.Equal(start.UtcDateTime.AddSeconds(11), new NetworkStateStore(scratch.Paths.State, clock, () => "Box").ListDevices().Single().LastActiveAt);
    }

    // ---- 5. Editable Device name on /pair + PATCH /v1/network/devices/{id} ---------------------------------

    [Theory]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148 Safari/604.1", null, "iPhone")]
    [InlineData("Mozilla/5.0 (iPad; CPU OS 18_0 like Mac OS X) AppleWebKit/605.1.15 Safari/604.1", null, "iPad")]
    [InlineData("Mozilla/5.0 (Linux; Android 14; Pixel 8 Build/AP2A.240905.003) AppleWebKit/537.36 Chrome/128.0.0.0 Mobile Safari/537.36", null, "Pixel 8")]
    [InlineData("Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 Chrome/128.0.0.0 Mobile Safari/537.36", "\"Pixel 8\"", "Pixel 8")]
    [InlineData("Mozilla/5.0 (Linux; Android 10; K) AppleWebKit/537.36 Chrome/128.0.0.0 Mobile Safari/537.36", "\"K\"", "Android Chrome")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 Version/18.0 Safari/605.1.15", null, "Mac Safari")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/128.0.0.0 Safari/537.36 Edg/128.0.0.0", null, "Windows Edge")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64; rv:130.0) Gecko/20100101 Firefox/130.0", null, "Linux Firefox")]
    [InlineData("", null, "Web browser")]
    public void DetectDeviceLabelFromHeaders_infers_clean_device_labels(string ua, string? modelHint, string expected)
    {
        var label = NetworkGatewayService.DetectDeviceLabelFromHeaders(ua, modelHint);
        Assert.Equal(expected, label);
        Assert.DoesNotContain("\u00B7", label, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pair_page_prefills_device_name_redeems_custom_or_fallback_label_and_patch_renames_device()
    {
        await using var scratch = new ScratchHost();
        var transport = new LoopbackTokenTransport(scratch.Paths.State);
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            NodeSettings.Load(scratch.Paths.Data),
            mdnsPacketSink: _ => { },
            tailscale: NoTailscale.Instance,
            autostartEnvironment: scratch.Autostart(),
            defaultComputerName: () => "Studio Box");
        await host.StartAsync();

        try
        {
            using var local = new HttpClient { BaseAddress = new Uri(transport.Started(host).Url!) };
            local.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", transport.Token);

            var policy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", sharedApps: ["photos"]);
            using (var enable = await local.PutAsJsonAsync("/v1/network/policy", policy.ToJson(), NodeJson.Options))
                Assert.Equal(HttpStatusCode.OK, enable.StatusCode);

            string code;
            string inviteId;
            int gwPort;
            using (var openResp = await local.PostAsJsonAsync("/v1/network/pair", new { ttlSeconds = 300, usageMode = "multi_device_window" }))
            {
                Assert.Equal(HttpStatusCode.OK, openResp.StatusCode);
                var openJson = JsonNode.Parse(await openResp.Content.ReadAsStringAsync())!;
                code = (string)openJson["code"]!;
                inviteId = (string)openJson["inviteId"]!;
                gwPort = new Uri((string)openJson["gatewayUrl"]!).Port;
            }
            var gwBase = $"https://127.0.0.1:{gwPort}";

            using var gwHandler = new HttpClientHandler { AllowAutoRedirect = false, ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
            using var gwClient = new HttpClient(gwHandler);

            // 1. GET /pair?app=photos (no ?code= secret in query!) pre-fills from Sec-CH-UA-Model / User-Agent and sets no-store.
            using (var pairReq = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/pair?app=photos&invite={Uri.EscapeDataString(inviteId)}"))
            {
                pairReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Linux; Android 10; K) Chrome/128.0.0.0 Mobile Safari/537.36");
                pairReq.Headers.TryAddWithoutValidation("Sec-CH-UA-Model", "\"Pixel 8\"");
                using var pairResp = await gwClient.SendAsync(pairReq);
                Assert.Equal(HttpStatusCode.OK, pairResp.StatusCode);
                Assert.Contains("Sec-CH-UA-Model", string.Join(",", pairResp.Headers.GetValues("Accept-CH")), StringComparison.Ordinal);
                var html = await pairResp.Content.ReadAsStringAsync();
                Assert.Contains("id=\"device-name\"", html, StringComparison.Ordinal);
                Assert.Contains("maxlength=\"64\"", html, StringComparison.Ordinal);
                Assert.Contains("placeholder=\"e.g. Phone\"", html, StringComparison.Ordinal);
                Assert.Contains("value=\"Pixel 8\"", html, StringComparison.Ordinal);
                Assert.DoesNotContain("\u00B7", html, StringComparison.Ordinal);
            }

            // 2. POST /pair/redeem trims & caps edited label to 64 chars.
            var longLabel = "  " + new string('A', 80) + "  ";
            string deviceId;
            using (var redeemReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/pair/redeem")
            {
                Content = JsonContent.Create(new { code, inviteId, label = longLabel, deviceKind = "mobile-browser", app = "photos" }),
            })
            {
                redeemReq.Headers.Add("Origin", gwBase);
                using var resp = await gwClient.SendAsync(redeemReq);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
                deviceId = (string)body["device"]!["id"]!;
                Assert.Equal(new string('A', 64), (string)body["device"]!["label"]!);
            }

            // 3. POST /pair/redeem with blank label falls back to User-Agent auto-detected label.
            using (var blankReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/pair/redeem")
            {
                Content = JsonContent.Create(new { code, inviteId, label = "   ", deviceKind = "mobile-browser", app = "photos" }),
            })
            {
                blankReq.Headers.Add("Origin", gwBase);
                blankReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) Safari/604.1");
                using var resp = await gwClient.SendAsync(blankReq);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
                Assert.Equal("iPhone", (string)body["device"]!["label"]!);
            }

            // 4. PATCH /v1/network/devices/{id} renames an existing device and persists cleanly.
            using (var patchReq = new HttpRequestMessage(HttpMethod.Patch, $"/v1/network/devices/{deviceId}")
            {
                Content = JsonContent.Create(new { label = "  Emma's iPhone  " }),
            })
            {
                using var resp = await local.SendAsync(patchReq);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
                Assert.Equal(deviceId, (string)body["id"]!);
                Assert.Equal("Emma's iPhone", (string)body["label"]!);
                Assert.Null(body["tokenSha256"]);
            }

            var persisted = new NetworkStateStore(scratch.Paths.State).ListDevices().Single(d => d.Id == deviceId);
            Assert.Equal("Emma's iPhone", persisted.Label);

            // 5. Negative PATCH validation: empty, overlong, control chars, invalid JSON -> 400; unknown id -> 404.
            foreach (var badLabel in new[] { "", "   ", new string('B', 65), "Bad\nName" })
            {
                using var badReq = new HttpRequestMessage(HttpMethod.Patch, $"/v1/network/devices/{deviceId}")
                {
                    Content = JsonContent.Create(new { label = badLabel }),
                };
                using var resp = await local.SendAsync(badReq);
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
                var err = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
                Assert.Equal("invalid_input", (string?)err["error"]?["code"]);
            }

            using (var badJsonReq = new HttpRequestMessage(HttpMethod.Patch, $"/v1/network/devices/{deviceId}")
            {
                Content = new StringContent("{not-json", Encoding.UTF8, "application/json"),
            })
            {
                using var resp = await local.SendAsync(badJsonReq);
                Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
                Assert.Equal("invalid_json", (string?)JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["error"]?["code"]);
            }

            using (var missingReq = new HttpRequestMessage(HttpMethod.Patch, "/v1/network/devices/dev_doesnotexist")
            {
                Content = JsonContent.Create(new { label = "Kitchen iPad" }),
            })
            {
                using var resp = await local.SendAsync(missingReq);
                Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
                Assert.Equal("not_found", (string?)JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["error"]?["code"]);
            }

            // Ensure failed validation left the stored label untouched.
            Assert.Equal("Emma's iPhone", new NetworkStateStore(scratch.Paths.State).ListDevices().Single(d => d.Id == deviceId).Label);
        }
        finally
        {
            await host.StopAsync();
        }
    }
}
