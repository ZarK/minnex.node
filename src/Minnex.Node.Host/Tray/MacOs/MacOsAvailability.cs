namespace Minnex.Node.Host.Tray.MacOs;

/// <summary>What the tray needs to know about the process to decide if a menu-bar item can show.</summary>
internal sealed record MacOsTrayEnvironment(
    bool IsMacOs,
    string? SshConnection,
    string? SshTty)
{
    public static MacOsTrayEnvironment FromProcess() => new(
        OperatingSystem.IsMacOS(),
        Environment.GetEnvironmentVariable("SSH_CONNECTION"),
        Environment.GetEnvironmentVariable("SSH_TTY"));
}

/// <summary>The outcome of the check whether a menu-bar item can show.</summary>
internal readonly record struct MacOsAvailability(bool CanTry, string Reason)
{
    /// <summary>The checks that need no call into the system. The window server check follows in the bridge.</summary>
    public static MacOsAvailability Decide(bool allowNativeStatusItem, MacOsTrayEnvironment environment)
    {
        if (!environment.IsMacOs) return new(false, "This is not macOS.");
        if (!allowNativeStatusItem) return new(false, "The native menu-bar item is not turned on for this adapter.");
        if (!string.IsNullOrEmpty(environment.SshConnection) || !string.IsNullOrEmpty(environment.SshTty))
            return new(false, "Remote session without a menu bar.");
        return new(true, "A menu-bar item can be tried.");
    }
}