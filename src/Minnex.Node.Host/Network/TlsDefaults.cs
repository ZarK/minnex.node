using System.Security.Authentication;
using System.Security.Cryptography;

namespace Minnex.Node.Host.Network;

/// <summary>Platform TLS startup switches and negotiated TLS group reporting.</summary>
public static class TlsDefaults
{
    public const string MacOsNetworkFrameworkSwitch = "System.Net.Security.UseNetworkFramework";

    /// <summary>
    /// Configures platform TLS defaults. Intentionally keeps <c>System.Net.Security.UseNetworkFramework</c>
    /// disabled on .NET 10 macOS to avoid dotnet/runtime#136439 (SIGABRT in SafeDeleteNwContext write-completion
    /// callback after Dispose when a peer closes during writes).
    /// </summary>
    public static void ConfigurePlatformTls(bool? isMacOs = null)
    {
        if (isMacOs ?? OperatingSystem.IsMacOS())
            AppContext.SetSwitch(MacOsNetworkFrameworkSwitch, false);
    }

    /// <summary>
    /// Resolves factual TLS protocol and key-exchange group visibility for <c>GET /v1/network/status</c>.
    /// </summary>
    public static (string? TlsProtocol, string? TlsKeyExchangeGroup, bool PostQuantumTlsActive) DescribeGatewayTls(
        bool isListening,
        SslProtocols? observedProtocol = null,
        bool? isMacOs = null,
        bool? osSupportsMlKem = null)
    {
        if (!isListening)
            return (null, null, false);

        var macOs = isMacOs ?? OperatingSystem.IsMacOS();
        var mlKemNative = osSupportsMlKem ?? MLKem.IsSupported;

        var protocol = observedProtocol switch
        {
            SslProtocols.Tls13 => "TLSv1.3",
            SslProtocols.Tls12 => "TLSv1.2",
            _ => macOs ? "TLSv1.2" : "TLSv1.3",
        };

        if (string.Equals(protocol, "TLSv1.3", StringComparison.Ordinal))
        {
            // OpenSSL 3.5+ on Linux and CNG PQ TLS on Windows 11 24H2+ negotiate hybrid X25519MLKEM768 by default
            // when native OS ML-KEM support is present; otherwise TLS 1.3 negotiates classical X25519.
            if (!macOs && mlKemNative)
                return ("TLSv1.3", "X25519MLKEM768", true);
            return ("TLSv1.3", "X25519", false);
        }

        return (protocol, "ECDHE", false);
    }
}
