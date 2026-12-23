namespace Minnex.Node.Host.Network;

/// <summary>Platform TLS startup switches applied before creating sockets, HttpClient, or Kestrel.</summary>
public static class TlsDefaults
{
    public const string MacOsNetworkFrameworkSwitch = "System.Net.Security.UseNetworkFramework";

    /// <summary>
    /// Enables Apple Network.framework on macOS so TLS 1.3 works natively instead of falling back to
    /// SecureTransport (which maxes out at TLS 1.2).
    /// </summary>
    public static void ConfigurePlatformTls(bool? isMacOs = null)
    {
        if (isMacOs ?? OperatingSystem.IsMacOS())
            AppContext.SetSwitch(MacOsNetworkFrameworkSwitch, true);
    }
}
