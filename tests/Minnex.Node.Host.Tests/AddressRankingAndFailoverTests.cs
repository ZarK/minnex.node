using System.Net;
using System.Net.NetworkInformation;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Pool;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Minnex.Node.Host.Tests;

public sealed class AddressRankingAndFailoverTests
{
    static readonly IPAddress LanIp = new([192, 168, 1, 54]);
    static readonly IPAddress LanPeerIp = new([192, 168, 1, 50]);
    static readonly IPAddress TailscaleIp = new([100, 112, 155, 56]);
    static readonly IPAddress TailscaleV6Ip = new([0xfd, 0x7a, 0x11, 0x5c, 0xa1, 0xe0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1]);
    static readonly IPAddress TailscaleV6PeerIp = new([0xfd, 0x7a, 0x11, 0x5c, 0xa1, 0xe0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x42]);
    static readonly IPAddress NatOnlyIp = new([10, 0, 2, 2]);
    static readonly IPAddress LinkLocalV4Ip = new([169, 254, 10, 20]);
    static readonly IPAddress LinkLocalV6Ip = new([0xfe, 0x80, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1]);
    static readonly IPAddress WslIp = new([172, 24, 80, 1]);
    static readonly IPAddress DockerIp = new([172, 17, 0, 1]);
    static readonly IPAddress VboxHostOnlyIp = new([192, 168, 56, 1]);
    static readonly IPAddress DeadLoopbackIp = new([127, 0, 0, 2]);

    [Fact]
    public void RankCandidates_prefers_lan_then_tailscale_and_deprioritizes_virtual_and_nat_only_addresses()
    {
        var candidates = new[]
        {
            new HostAddressCandidate(NatOnlyIp, "eth0", "QEMU SLIRP NAT", NetworkInterfaceType.Ethernet, 0, ""),
            new HostAddressCandidate(LinkLocalV4Ip, "Ethernet", "APIPA Link-Local", NetworkInterfaceType.Ethernet, 0, ""),
            new HostAddressCandidate(WslIp, "vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet, 0, ""),
            new HostAddressCandidate(DockerIp, "docker0", "Docker bridge", NetworkInterfaceType.Ethernet, 0, ""),
            new HostAddressCandidate(VboxHostOnlyIp, "Ethernet 2", "VirtualBox Host-Only Ethernet Adapter", NetworkInterfaceType.Ethernet, 0, ""),
            new HostAddressCandidate(TailscaleIp, "Tailscale", "Tailscale Tunnel", NetworkInterfaceType.Tunnel, 0, ""),
            new HostAddressCandidate(TailscaleV6Ip, "Tailscale", "Tailscale Tunnel", NetworkInterfaceType.Tunnel, 0, ""),
            new HostAddressCandidate(LanIp, "Wi-Fi", "Intel Wi-Fi 6 AX200", NetworkInterfaceType.Wireless80211, 0, ""),
        };

        var ranked = HostAddresses.RankCandidates(candidates);

        // Link-local must be excluded completely.
        Assert.DoesNotContain(ranked, c => c.Address.Equals(LinkLocalV4Ip));

        // Physical LAN IPv4 must be first, followed by Tailscale IPv4.
        Assert.Equal(LanIp, ranked[0].Address);
        Assert.Equal("lan", ranked[0].Kind);
        Assert.Equal(TailscaleIp, ranked[1].Address);
        Assert.Equal("tailscale", ranked[1].Kind);

        // Tailscale IPv6 must also be classified as tailscale and ranked above virtual adapters.
        var tsV6 = ranked.Single(c => c.Address.Equals(TailscaleV6Ip));
        Assert.Equal("tailscale", tsV6.Kind);
        var nat = ranked.Single(c => c.Address.Equals(NatOnlyIp));
        Assert.Equal("virtual", nat.Kind);
        Assert.True(tsV6.Rank < nat.Rank);

        // All virtual/VM/container/NAT-only addresses must rank below LAN and Tailscale.
        foreach (var virtualIp in new[] { NatOnlyIp, WslIp, DockerIp, VboxHostOnlyIp })
        {
            var entry = ranked.Single(c => c.Address.Equals(virtualIp));
            Assert.Equal("virtual", entry.Kind);
            Assert.True(entry.Rank > ranked[0].Rank);
            Assert.True(entry.Rank > ranked[1].Rank);
        }
    }

    [Fact]
    public void BuildCandidateBaseUrls_orders_primary_then_ips_deduplicates_skips_invalid_and_honors_preferred()
    {
        var lanHost = LanPeerIp.ToString();
        var tsHost = TailscaleIp.ToString();
        var tsV6Host = TailscaleV6PeerIp.ToString();
        var peer = new PoolPeerConfig(
            Id: "peer-1",
            Name: "Peer",
            BaseUrl: $"https://{lanHost}:8443/",
            BearerToken: "tok",
            TlsCertSha256: null,
            IpAddresses:
            [
                lanHost,                      // duplicate of BaseUrl host
                tsHost,                       // Tailscale IPv4
                "not-an-ip",                  // invalid
                LinkLocalV4Ip.ToString(),     // link-local
                IPAddress.Any.ToString(),     // unspecified
                LinkLocalV6Ip.ToString(),     // IPv6 link-local
                tsV6Host,                     // Tailscale IPv6
                tsHost,                       // duplicate IPv4
            ]);

        var candidates = HttpPeerAnalysisClient.BuildCandidateBaseUrls(peer);
        Assert.Equal(
            [
                $"https://{lanHost}:8443",
                $"https://{tsHost}:8443",
                $"https://[{tsV6Host}]:8443",
            ],
            candidates);

        // Cached working base URL moves to the front.
        var cached = HttpPeerAnalysisClient.BuildCandidateBaseUrls(peer, $"https://{tsHost}:8443");
        Assert.Equal($"https://{tsHost}:8443", cached[0]);
        Assert.Equal($"https://{lanHost}:8443", cached[1]);
    }

    [Fact]
    public async Task HttpPeerAnalysisClient_fails_over_to_saved_ip_with_cert_pinning_and_caches_working_url()
    {
        using var cert = CreateSelfSignedCert("CN=minnex-test-peer", IPAddress.Loopback, DeadLoopbackIp);
        var certPin = Convert.ToHexStringLower(SHA256.HashData(cert.RawData));
        var hits = 0;

        await using var server = await StartFakePeerServerAsync(IPAddress.Loopback, cert, "secret-token", () => Interlocked.Increment(ref hits));
        var port = server.Port;

        // Primary BaseUrl uses a non-listening loopback alias, fallback uses IPAddress.Loopback.
        var peer = new PoolPeerConfig(
            Id: "peer-failover",
            Name: "Failover Peer",
            BaseUrl: $"https://{DeadLoopbackIp}:{port}",
            BearerToken: "secret-token",
            TlsCertSha256: certPin,
            IpAddresses: ["invalid-addr", IPAddress.Loopback.ToString()]);

        var request = new LibraryAnalyzeRequest(
            Items: [new LibraryAnalyzeItem("item-1", [1, 2, 3], [4, 5, 6])],
            Stages: ["visual"],
            ModelPins: new Dictionary<string, ModelPin>(),
            Lane: "background");

        using var client = new HttpPeerAnalysisClient(requestTimeout: TimeSpan.FromSeconds(5));
        var resp1 = await client.AnalyzeAsync(peer, request, CancellationToken.None);
        Assert.Single(resp1.Results);
        Assert.Equal("item-1", resp1.Results[0].Id);
        Assert.Equal(1, Volatile.Read(ref hits));

        // Second call succeeds again using the cached working address.
        var resp2 = await client.AnalyzeAsync(peer, request, CancellationToken.None);
        Assert.Single(resp2.Results);
        Assert.Equal(2, Volatile.Read(ref hits));
    }

    [Fact]
    public async Task HttpPeerAnalysisClient_fails_closed_when_fallback_peer_certificate_pin_mismatches()
    {
        using var serverCert = CreateSelfSignedCert("CN=minnex-wrong-peer", IPAddress.Loopback);
        using var expectedCert = CreateSelfSignedCert("CN=minnex-expected-peer", IPAddress.Loopback);
        var wrongPin = Convert.ToHexStringLower(SHA256.HashData(expectedCert.RawData));
        var hits = 0;

        await using var server = await StartFakePeerServerAsync(IPAddress.Loopback, serverCert, "secret-token", () => Interlocked.Increment(ref hits));
        var peer = new PoolPeerConfig(
            Id: "peer-mismatch",
            Name: "Mismatch Peer",
            BaseUrl: $"https://{DeadLoopbackIp}:{server.Port}",
            BearerToken: "secret-token",
            TlsCertSha256: wrongPin,
            IpAddresses: [IPAddress.Loopback.ToString()]);

        var request = new LibraryAnalyzeRequest(
            Items: [new LibraryAnalyzeItem("item-1", [1, 2, 3], [4, 5, 6])],
            Stages: ["visual"],
            ModelPins: new Dictionary<string, ModelPin>(),
            Lane: "background");

        using var client = new HttpPeerAnalysisClient(requestTimeout: TimeSpan.FromSeconds(5));
        var ex = await Assert.ThrowsAsync<PeerNodeException>(() => client.AnalyzeAsync(peer, request, CancellationToken.None));
        Assert.Equal("peer_unreachable", ex.Code);
        Assert.Equal(0, Volatile.Read(ref hits));
    }

    static X509Certificate2 CreateSelfSignedCert(string subject, params IPAddress[] sanIps)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(subject, ecdsa, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var ip in sanIps)
            san.AddIpAddress(ip);
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }

    static async Task<FakePeerServer> StartFakePeerServerAsync(
        IPAddress bindIp,
        X509Certificate2 cert,
        string expectedToken,
        Action onRequest)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(bindIp, 0, listen =>
            {
                listen.Protocols = HttpProtocols.Http1AndHttp2;
                listen.UseHttps(https =>
                {
                    https.ServerCertificate = cert;
                    https.SslProtocols = OperatingSystem.IsMacOS()
                        ? (SslProtocols.Tls12 | SslProtocols.Tls13)
                        : SslProtocols.Tls13;
                });
            });
        });

        var app = builder.Build();
        app.MapPost("/node/v1/library/analyze", async (HttpContext ctx) =>
        {
            if (ctx.Request.Headers.Authorization != $"Bearer {expectedToken}")
                return Results.Unauthorized();
            onRequest();
            var response = new JsonObject
            {
                ["results"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = "item-1",
                        ["outputs"] = TestStageOutputs.BuildOutputsForStages(["visual"]),
                    },
                },
                ["models"] = new JsonArray(),
            };
            await ctx.Response.WriteAsJsonAsync(response);
            return Results.Empty;
        });

        await app.StartAsync();
        var address = app.Urls.First();
        var port = new Uri(address).Port;
        return new FakePeerServer(app, port);
    }

    [Fact]
    public void Reachable_addresses_exclude_commercial_vpn_suppress_ipv6_when_ipv4_exists_and_label_dual_nics_distinctly()
    {
        const NetworkInterfaceType propVirtual = (NetworkInterfaceType)53;
        var protonVpnIp = IPAddress.Parse("10.2.0.2"); // memex-publish-allow: private-host
        var tailscaleV4 = IPAddress.Parse("100.64.10.20"); // memex-publish-allow: private-host
        var tailscaleV6 = IPAddress.Parse("fd7a:115c:a1e0::20"); // memex-publish-allow: private-host
        var ethernetV4 = IPAddress.Parse("192.168.1.40"); // memex-publish-allow: private-host
        var wifiV4 = IPAddress.Parse("192.168.1.41"); // memex-publish-allow: private-host
        var wifiV6 = IPAddress.Parse("2001:db8::41");

        // 1. Commercial WireGuard/ProtonVPN on Windows PropVirtual (53) must classify as virtual and never steal LAN,
        //    while Tailscale on PropVirtual (53) stays tailscale and IPv6 is suppressed when IPv4 exists.
        var reachable = HostAddresses.SelectReachableAddresses(
        [
            new HostAddressCandidate(protonVpnIp, "ProtonVPN", "WireGuard Tunnel", propVirtual, 0, ""),
            new HostAddressCandidate(tailscaleV4, "Tailscale", "Tailscale Tunnel", propVirtual, 0, ""),
            new HostAddressCandidate(tailscaleV6, "Tailscale", "Tailscale Tunnel", propVirtual, 0, ""),
            new HostAddressCandidate(wifiV4, "Wi-Fi", "Intel Wi-Fi 6", NetworkInterfaceType.Wireless80211, 0, ""),
            new HostAddressCandidate(wifiV6, "Wi-Fi", "Intel Wi-Fi 6", NetworkInterfaceType.Wireless80211, 0, ""),
            new HostAddressCandidate(ethernetV4, "Ethernet", "10Gbit Network Adapter", NetworkInterfaceType.Ethernet, 0, ""),
        ]);

        Assert.DoesNotContain(reachable, c => c.Address.Equals(protonVpnIp));
        Assert.All(reachable, c => Assert.Equal(System.Net.Sockets.AddressFamily.InterNetwork, c.Address.AddressFamily));
        Assert.Equal([ethernetV4, wifiV4, tailscaleV4], reachable.Select(c => c.Address).ToArray());
        Assert.Equal("lan", reachable[0].Kind);
        Assert.Equal("lan", reachable[1].Kind);
        Assert.Equal("tailscale", reachable[2].Kind);

        // ProtonVPN must explicitly classify as virtual.
        var classifiedVpn = HostAddresses.Classify(protonVpnIp, "ProtonVPN", "WireGuard Tunnel", propVirtual);
        Assert.Equal("virtual", classifiedVpn.Kind);

        // 2. On a pure IPv6-only host (zero IPv4), IPv6 candidates remain available as fallback.
        var v6Only = HostAddresses.SelectReachableAddresses(
        [
            new HostAddressCandidate(wifiV6, "Wi-Fi", "Wi-Fi", NetworkInterfaceType.Wireless80211, 0, ""),
            new HostAddressCandidate(tailscaleV6, "Tailscale", "Tailscale Tunnel", propVirtual, 0, ""),
        ]);
        Assert.Equal([tailscaleV6, wifiV6], v6Only.Select(c => c.Address).ToArray());

        // 3. Dual LAN + Tailscale options label Ethernet & Wi-Fi distinctly with IPs, and include Tailscale on wildcard bind.
        var dualOptions = NetworkGatewayService.BuildPairingAddressOptionsForCandidates(
            port: 34500,
            gatewayUrl: $"https://{ethernetV4}:34500",
            candidates: reachable,
            includeTailscale: true,
            tailscaleDnsName: null,
            code: "ABCD-EFGH");
        Assert.Equal(3, dualOptions.Count);
        Assert.Equal($"Ethernet ({ethernetV4})", dualOptions[0].Label);
        Assert.Equal($"Wi-Fi ({wifiV4})", dualOptions[1].Label);
        Assert.Equal("Tailscale", dualOptions[2].Label);

        // 4. Single LAN + Tailscale uses concise "Home network" and "Tailscale" labels.
        var singleLanOptions = NetworkGatewayService.BuildPairingAddressOptionsForCandidates(
            port: 34500,
            gatewayUrl: $"https://{ethernetV4}:34500",
            candidates: [reachable[0], reachable[2]],
            includeTailscale: true,
            tailscaleDnsName: null,
            code: "ABCD-EFGH");
        Assert.Equal(2, singleLanOptions.Count);
        Assert.Equal("Home network", singleLanOptions[0].Label);
        Assert.Equal("Tailscale", singleLanOptions[1].Label);
    }

    sealed class FakePeerServer(WebApplication app, int port) : IAsyncDisposable
    {
        public int Port { get; } = port;
        public ValueTask DisposeAsync() => app.DisposeAsync();
    }
}
