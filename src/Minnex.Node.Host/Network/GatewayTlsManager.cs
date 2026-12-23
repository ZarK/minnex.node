using System.Diagnostics;
using System.Net;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Minnex.Node.Host.Network;

/// <summary>Result of resolving the TLS certificate for the Minnex.Node HTTPS gateway.</summary>
public sealed record GatewayTlsMaterial(
    string Mode,
    bool TrustedByDefault,
    X509Certificate2 ServerCertificate,
    string ServerCertSha256,
    byte[]? LocalRootCaDer,
    string? LocalRootCaSha256,
    string? TailscaleDnsName = null,
    X509Certificate2? TailscaleCertificate = null,
    string? TailscaleCertSha256 = null,
    bool TailscaleHttpsTrusted = false) : IDisposable
{
    public void Dispose()
    {
        ServerCertificate.Dispose();
        if (TailscaleCertificate is not null && !ReferenceEquals(TailscaleCertificate, ServerCertificate))
            TailscaleCertificate.Dispose();
    }
}

/// <summary>Optional provider that checks for and obtains a Tailscale HTTPS certificate.</summary>
public interface ITailscaleCertProvider
{
    (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir);
}

/// <summary>Default Tailscale certificate provider using the local <c>tailscale</c> CLI when present.</summary>
public sealed class CliTailscaleCertProvider(TimeProvider? time = null) : ITailscaleCertProvider
{
    static readonly TimeSpan NegativeCacheDuration = TimeSpan.FromMinutes(10);
    readonly TimeProvider _time = time ?? TimeProvider.System;
    readonly Lock _gate = new();
    DateTime? _lastFailureUtc;

    public (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var certPath = Path.Combine(tlsDir, "tailscale-cert.pem");
        var keyPath = Path.Combine(tlsDir, "tailscale-key.pem");

        // Fast path: reuse a cached valid Tailscale cert on disk (> 7 days remaining) without spawning the CLI.
        if (TryLoadCachedTailscaleCert(certPath, keyPath, now) is { } cachedDns)
            return (cachedDns, certPath, keyPath);

        lock (_gate)
        {
            if (_lastFailureUtc is { } lastFail && (now - lastFail) < NegativeCacheDuration)
                return null;
        }

        var dnsName = TryDetectTailscaleDomain();
        if (dnsName is null)
        {
            lock (_gate) _lastFailureUtc = now;
            return null;
        }

        Directory.CreateDirectory(tlsDir);
        if (!BoundedProcess.TryRun("tailscale", ["cert", "--cert-file", certPath, "--key-file", keyPath, dnsName], TimeSpan.FromSeconds(5), out _))
        {
            lock (_gate) _lastFailureUtc = now;
            return null;
        }
        if (!File.Exists(certPath) || !File.Exists(keyPath))
        {
            lock (_gate) _lastFailureUtc = now;
            return null;
        }

        lock (_gate) _lastFailureUtc = null;
        return (dnsName, certPath, keyPath);
    }

    static string? TryLoadCachedTailscaleCert(string certPath, string keyPath, DateTime utcNow)
    {
        if (!File.Exists(certPath) || !File.Exists(keyPath)) return null;
        try
        {
            using var existing = X509CertificateLoader.LoadCertificateFromFile(certPath);
            if (existing.NotBefore.ToUniversalTime() > utcNow || existing.NotAfter.ToUniversalTime() <= utcNow.AddDays(7))
                return null;
            if (existing.Extensions["2.5.29.17"] is X509SubjectAlternativeNameExtension sanExt)
            {
                foreach (var dns in sanExt.EnumerateDnsNames())
                {
                    if (!string.IsNullOrWhiteSpace(dns) && dns.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase))
                        return dns.Trim().TrimEnd('.');
                }
            }
        }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
        {
            // Fall through to fresh CLI acquisition.
        }
        return null;
    }

    static string? TryDetectTailscaleDomain()
    {
        if (!BoundedProcess.TryRun("tailscale", ["status", "--json"], TimeSpan.FromSeconds(3), out var stdout) || string.IsNullOrWhiteSpace(stdout))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(stdout);
            if (!doc.RootElement.TryGetProperty("CertDomains", out var domains) || domains.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var item in domains.EnumerateArray())
            {
                var name = item.GetString()?.Trim().TrimEnd('.');
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
        }
        catch (JsonException) { }
        return null;
    }
}

/// <summary>
/// Resolves TLS certificates for the HTTPS gateway in priority order:
/// 1) user-configured custom certificate, 2) Tailscale HTTPS certificate, 3) machine-local root CA
/// (0600 private key in <c>state/tls/</c>) issuing short-lived SAN certificates for local/LAN/VPN addresses.
/// </summary>
public sealed class GatewayTlsManager(
    string stateDir,
    TimeProvider? time = null,
    ITailscaleCertProvider? tailscale = null)
{
    readonly string _tlsDir = Path.Combine(stateDir, "tls");
    readonly TimeProvider _time = time ?? TimeProvider.System;
    readonly ITailscaleCertProvider _tailscale = tailscale ?? new CliTailscaleCertProvider(time);

    public string RootCaCertPath => Path.Combine(_tlsDir, "ca-cert.pem");
    public string RootCaKeyPath => Path.Combine(_tlsDir, "ca-key.pem");
    public string LeafCertPath => Path.Combine(_tlsDir, "leaf-cert.pem");
    public string LeafKeyPath => Path.Combine(_tlsDir, "leaf-key.pem");

    public GatewayTlsMaterial Resolve(
        NetworkSettings settings,
        string computerName,
        IReadOnlyList<IPAddress>? sanAddresses = null,
        string? localMdnsHost = null)
    {
        Directory.CreateDirectory(_tlsDir);

        // 1. User-configured custom certificate.
        if (settings.TlsCertPath is not null && settings.TlsKeyPath is not null)
        {
            var cert = LoadFromPemForKestrel(settings.TlsCertPath, settings.TlsKeyPath);
            var sha = Convert.ToHexStringLower(cert.GetCertHash(HashAlgorithmName.SHA256));
            return new GatewayTlsMaterial("custom", TrustedByDefault: true, cert, sha, LocalRootCaDer: null, LocalRootCaSha256: null);
        }

        var resolvedSans = sanAddresses ?? HostAddresses.GetLocalAddresses();
        var shouldTryTailscale = settings.TailscaleEnabled
            || settings.TailscaleOnly
            || (IsWildcardOrTailscaleBind(settings.BindAddress) && resolvedSans.Any(HostAddresses.IsTailscaleAddress));

        // 2. Tailscale HTTPS certificate: primary when explicitly enabled / Tailscale-only,
        //    or paired alongside the local CA leaf via SNI when automatically detected on a wildcard bind.
        X509Certificate2? tailscaleCert = null;
        string? tailscaleSha = null;
        string? tailscaleDnsName = null;
        if (shouldTryTailscale && _tailscale.TryAcquireCertificate(_tlsDir) is { } ts)
        {
            tailscaleCert = LoadFromPemForKestrel(ts.CertPemPath, ts.KeyPemPath);
            tailscaleSha = Convert.ToHexStringLower(tailscaleCert.GetCertHash(HashAlgorithmName.SHA256));
            tailscaleDnsName = ts.DnsName;
            if (settings.TailscaleEnabled || settings.TailscaleOnly)
            {
                return new GatewayTlsMaterial(
                    "tailscale",
                    TrustedByDefault: true,
                    tailscaleCert,
                    tailscaleSha,
                    LocalRootCaDer: null,
                    LocalRootCaSha256: null,
                    TailscaleDnsName: tailscaleDnsName,
                    TailscaleCertificate: tailscaleCert,
                    TailscaleCertSha256: tailscaleSha,
                    TailscaleHttpsTrusted: true);
            }
        }

        // 3. Machine-local Root CA + persisted short-lived SAN leaf certificate (plus optional Tailscale SNI cert).
        try
        {
            var (caCert, caKey) = LoadOrCreateRootCa(computerName);
            using (caCert)
            using (caKey)
            {
                var caDer = caCert.RawData;
                var caSha = Convert.ToHexStringLower(caCert.GetCertHash(HashAlgorithmName.SHA256));
                var leaf = LoadOrCreateLeaf(caCert, caKey, computerName, resolvedSans, localMdnsHost);
                var leafSha = Convert.ToHexStringLower(leaf.GetCertHash(HashAlgorithmName.SHA256));
                return new GatewayTlsMaterial(
                    "local-ca",
                    TrustedByDefault: false,
                    leaf,
                    leafSha,
                    caDer,
                    caSha,
                    TailscaleDnsName: tailscaleDnsName,
                    TailscaleCertificate: tailscaleCert,
                    TailscaleCertSha256: tailscaleSha,
                    TailscaleHttpsTrusted: tailscaleCert is not null);
            }
        }
        catch
        {
            tailscaleCert?.Dispose();
            throw;
        }
    }

    static bool IsWildcardOrTailscaleBind(string? bindAddress)
    {
        if (string.IsNullOrWhiteSpace(bindAddress)) return true;
        if (string.Equals(bindAddress, "0.0.0.0", StringComparison.Ordinal)
            || string.Equals(bindAddress, "::", StringComparison.Ordinal))
        {
            return true;
        }
        return IPAddress.TryParse(bindAddress, out var ip) && HostAddresses.IsTailscaleAddress(ip);
    }

    (X509Certificate2 Cert, ECDsa Key) LoadOrCreateRootCa(string computerName)
    {
        var now = _time.GetUtcNow();
        if (File.Exists(RootCaCertPath) && File.Exists(RootCaKeyPath))
        {
            var existingCert = X509CertificateLoader.LoadCertificateFromFile(RootCaCertPath);
            if (existingCert.NotAfter > now.UtcDateTime.AddDays(30))
            {
                var key = ECDsa.Create();
                key.ImportFromPem(File.ReadAllText(RootCaKeyPath));
                return (existingCert, key);
            }
            existingCert.Dispose();
        }

        var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var subject = $"CN=Minnex Local Root CA ({SanitizeCn(computerName)}), O=Minnex";
        var request = new CertificateRequest(subject, caKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: true, pathLengthConstraint: 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        var cert = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(10));
        WriteAtomicText(RootCaCertPath, cert.ExportCertificatePem() + "\n");
        WriteAtomicPrivate(RootCaKeyPath, caKey.ExportPkcs8PrivateKeyPem() + "\n");
        return (cert, caKey);
    }

    X509Certificate2 LoadOrCreateLeaf(
        X509Certificate2 caCert,
        ECDsa caKey,
        string computerName,
        IReadOnlyList<IPAddress> sanAddresses,
        string? localMdnsHost)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var expectedDns = BuildExpectedDnsNames(Environment.MachineName, localMdnsHost);
        if (File.Exists(LeafCertPath) && File.Exists(LeafKeyPath))
        {
            try
            {
                var existing = X509Certificate2.CreateFromPemFile(LeafCertPath, LeafKeyPath);
                var returned = false;
                try
                {
                    if (IsLeafReusable(existing, caCert, now, expectedDns, sanAddresses))
                    {
                        if (OperatingSystem.IsMacOS())
                        {
                            returned = true;
                            return existing;
                        }

                        return RehydratePkcs12ForKestrel(existing);
                    }
                }
                finally
                {
                    if (!returned) existing.Dispose();
                }
            }
            catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
            {
                // Corrupt or unreadable persisted leaf; regenerate cleanly below.
            }
        }

        return IssueShortLivedLeaf(caCert, caKey, computerName, sanAddresses, expectedDns);
    }

    internal static bool IsLeafReusable(
        X509Certificate2 leaf,
        X509Certificate2 rootCa,
        DateTime utcNow,
        IReadOnlyList<string> expectedDnsNames,
        IReadOnlyList<IPAddress> expectedIpAddresses)
    {
        if (!leaf.HasPrivateKey) return false;
        if (leaf.NotBefore.ToUniversalTime() > utcNow) return false;
        if (leaf.NotAfter.ToUniversalTime() <= utcNow.AddDays(7)) return false;

        // Verify the leaf is signed by the current local Root CA.
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(rootCa);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationTime = utcNow;
        if (!chain.Build(leaf)) return false;

        // Verify SANs cover every expected DNS name and IP address.
        var sanExt = leaf.Extensions["2.5.29.17"] as X509SubjectAlternativeNameExtension;
        if (sanExt is null) return false;

        var certDns = new HashSet<string>(sanExt.EnumerateDnsNames(), StringComparer.OrdinalIgnoreCase);
        foreach (var dns in expectedDnsNames)
        {
            if (!certDns.Contains(dns)) return false;
        }

        var certIps = new HashSet<IPAddress>(sanExt.EnumerateIPAddresses());
        foreach (var ip in expectedIpAddresses)
        {
            if (!certIps.Contains(ip)) return false;
        }

        return true;
    }

    internal static List<string> BuildExpectedDnsNames(string hostName, string? localMdnsHost = null)
    {
        var names = new List<string> { "localhost" };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost" };
        void Add(string? candidate)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && seen.Add(candidate.Trim()))
                names.Add(candidate.Trim());
        }
        if (!string.IsNullOrWhiteSpace(hostName))
        {
            Add(hostName);
            if (!hostName.Contains('.', StringComparison.Ordinal))
                Add($"{hostName}.local");
        }
        Add(HostAddresses.NormalizeLocalMdnsHost(localMdnsHost ?? hostName));
        return names;
    }

    X509Certificate2 IssueShortLivedLeaf(
        X509Certificate2 caCert,
        ECDsa caKey,
        string computerName,
        IReadOnlyList<IPAddress> sanAddresses,
        IReadOnlyList<string> expectedDnsNames)
    {
        var now = _time.GetUtcNow();
        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var subject = $"CN=Minnex Node ({SanitizeCn(computerName)})";
        var request = new CertificateRequest(subject, leafKey, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], critical: false));

        var san = new SubjectAlternativeNameBuilder();
        foreach (var dns in expectedDnsNames) san.AddDnsName(dns);
        foreach (var ip in sanAddresses) san.AddIpAddress(ip);
        request.CertificateExtensions.Add(san.Build());

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        if (serial[0] == 0) serial[0] = 1;
        using var issuerWithKey = caCert.HasPrivateKey ? null : caCert.CopyWithPrivateKey(caKey);
        var issuer = issuerWithKey ?? caCert;
        using var signed = request.Create(issuer, now.AddMinutes(-5), now.AddDays(30), serial);

        WriteAtomicText(LeafCertPath, signed.ExportCertificatePem() + "\n");
        WriteAtomicPrivate(LeafKeyPath, leafKey.ExportPkcs8PrivateKeyPem() + "\n");

        // On macOS, CopyWithPrivateKey returns an in-memory SecKeyRef-backed certificate that Kestrel serves
        // directly without Keychain writes or the unsupported EphemeralKeySet PKCS#12 flag.
        if (OperatingSystem.IsMacOS())
            return signed.CopyWithPrivateKey(leafKey);

        // On Windows Schannel requires a temporary CNG key container (DefaultKeySet) for Kestrel TLS;
        // on Linux, EphemeralKeySet keeps the private key in memory.
        using var leafWithKey = signed.CopyWithPrivateKey(leafKey);
        return RehydratePkcs12ForKestrel(leafWithKey);
    }

    static void WriteAtomicText(string path, string text)
    {
        var temp = $"{path}.{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.tmp";
        File.WriteAllText(temp, text);
        try { File.Move(temp, path, overwrite: true); }
        catch { try { File.Delete(temp); } catch (IOException) { } throw; }
    }

    static void WriteAtomicPrivate(string path, string text)
    {
        var temp = $"{path}.{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.tmp";
        AppRecordWriter.WritePrivate(temp, text);
        try { File.Move(temp, path, overwrite: true); }
        catch { try { File.Delete(temp); } catch (IOException) { } throw; }
    }

    static X509Certificate2 LoadFromPemForKestrel(string certPath, string keyPath)
    {
        if (OperatingSystem.IsMacOS())
            return X509Certificate2.CreateFromPemFile(certPath, keyPath);

        using var loaded = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        return RehydratePkcs12ForKestrel(loaded);
    }

    static X509Certificate2 RehydratePkcs12ForKestrel(X509Certificate2 certWithKey)
    {
        var flags = OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
        var pfxBytes = certWithKey.Export(X509ContentType.Pkcs12);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfxBytes, null, flags);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pfxBytes);
        }
    }

    static string SanitizeCn(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (char.IsLetterOrDigit(ch) || ch is ' ' or '-' or '_' or '.') sb.Append(ch);
        }
        var result = sb.ToString().Trim();
        return result.Length == 0 ? "Minnex" : result;
    }
}

/// <summary>Generates an Apple <c>.mobileconfig</c> configuration profile installing the machine-local Minnex Root CA.</summary>
public static class MobileConfigGenerator
{
    public const string ContentType = "application/x-apple-aspen-config";

    public static string Generate(byte[] rootCaDer, string computerName)
    {
        ArgumentNullException.ThrowIfNull(rootCaDer);
        if (rootCaDer.Length == 0) throw new ArgumentException("Root CA DER bytes must not be empty.", nameof(rootCaDer));

        var safeName = SecurityElement.Escape(string.IsNullOrWhiteSpace(computerName) ? "Minnex" : computerName.Trim()) ?? "Minnex";
        var sha = SHA256.HashData(rootCaDer);
        var profileUuid = DeterministicUuid(sha, 0);
        var certUuid = DeterministicUuid(sha, 1);
        var base64Cert = Convert.ToBase64String(rootCaDer, Base64FormattingOptions.InsertLineBreaks);

        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>PayloadContent</key>
              <array>
                <dict>
                  <key>PayloadCertificateFileName</key>
                  <string>minnex-local-ca.cer</string>
                  <key>PayloadContent</key>
                  <data>
            {base64Cert}
                  </data>
                  <key>PayloadDescription</key>
                  <string>Installs the local Minnex Root CA certificate for {safeName}.</string>
                  <key>PayloadDisplayName</key>
                  <string>Minnex Local Root CA ({safeName})</string>
                  <key>PayloadIdentifier</key>
                  <string>local.minnex.node.ca.{certUuid}</string>
                  <key>PayloadType</key>
                  <string>com.apple.security.root</string>
                  <key>PayloadUUID</key>
                  <string>{certUuid}</string>
                  <key>PayloadVersion</key>
                  <integer>1</integer>
                </dict>
              </array>
              <key>PayloadDescription</key>
              <string>Trusts the local HTTPS gateway certificate for {safeName} on your local network.</string>
              <key>PayloadDisplayName</key>
              <string>Minnex HTTPS ({safeName})</string>
              <key>PayloadIdentifier</key>
              <string>local.minnex.node.profile.{profileUuid}</string>
              <key>PayloadOrganization</key>
              <string>Minnex</string>
              <key>PayloadRemovalDisallowed</key>
              <false/>
              <key>PayloadType</key>
              <string>Configuration</string>
              <key>PayloadUUID</key>
              <string>{profileUuid}</string>
              <key>PayloadVersion</key>
              <integer>1</integer>
            </dict>
            </plist>
            """;
    }

    static string DeterministicUuid(byte[] seed, byte salt)
    {
        var input = new byte[seed.Length + 1];
        Array.Copy(seed, input, seed.Length);
        input[^1] = salt;
        var hash = SHA256.HashData(input);
        Span<byte> bytes = stackalloc byte[16];
        hash.AsSpan(0, 16).CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes).ToString("D").ToUpperInvariant();
    }
}
