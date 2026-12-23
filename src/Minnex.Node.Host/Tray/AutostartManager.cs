using System.Security;
using System.Text;
using Minnex.Node.Host.Broker;

namespace Minnex.Node.Host.Tray;

/// <summary>Snapshot of the per-user sign-in autostart configuration.</summary>
public sealed record AutostartStatusView(
    bool Enabled,
    string Platform,
    string EntryPath,
    bool Supported);

/// <summary>Injectable target environment for <see cref="AutostartManager"/> (allows scratch-isolated testing across all platforms).</summary>
public sealed record AutostartEnvironment(
    string Platform,
    string ConfigRoot,
    string ExecutablePath)
{
    public static AutostartEnvironment Current()
    {
        var exe = Environment.ProcessPath ?? Path.GetFullPath("minnex-node");
        var platform = OperatingSystem.IsWindows() ? "windows"
            : OperatingSystem.IsMacOS() ? "macos"
            : "linux";

        var autostartOverride = Environment.GetEnvironmentVariable("MINNEX_AUTOSTART_DIR");
        if (!string.IsNullOrWhiteSpace(autostartOverride) && Path.IsPathFullyQualified(autostartOverride))
            return new AutostartEnvironment(platform, autostartOverride, exe);

        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var startup = Path.Combine(appData, "Microsoft", "Windows", "Start Menu", "Programs", "Startup");
            return new AutostartEnvironment("windows", startup, exe);
        }
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return new AutostartEnvironment("macos", Path.Combine(home, "Library", "LaunchAgents"), exe);
        }
        var xdgConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var linuxConfig = !string.IsNullOrWhiteSpace(xdgConfig)
            ? xdgConfig
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return new AutostartEnvironment("linux", Path.Combine(linuxConfig, "systemd", "user"), exe);
    }
}

/// <summary>
/// Manages per-user sign-in autostart ("Start Minnex Node automatically when I sign in") across Windows (Startup folder),
/// macOS (LaunchAgents plist), and Linux (systemd user unit + default.target.wants) without elevation.
/// </summary>
public sealed class AutostartManager(AutostartEnvironment? environment = null)
{
    static readonly char[] ForbiddenPathChars = ['"', '&', '|', '<', '>', '%', '`', ';', '$', '\r', '\n', '\0'];

    readonly AutostartEnvironment _env = environment ?? AutostartEnvironment.Current();
    readonly object _gate = new();

    public event Action? Changed;

    public AutostartStatusView GetStatus()
    {
        lock (_gate)
        {
            var entryPath = EntryPathFor(_env);
            var enabled = _env.Platform switch
            {
                "linux" => File.Exists(entryPath) && (File.Exists(LinuxWantsLinkPath(_env)) || Directory.Exists(LinuxWantsLinkPath(_env))),
                _ => File.Exists(entryPath),
            };
            return new AutostartStatusView(enabled, _env.Platform, entryPath, Supported: true);
        }
    }

    public AutostartStatusView SetEnabled(bool enabled)
    {
        AutostartStatusView status;
        lock (_gate)
        {
            if (enabled)
                EnableLocked();
            else
                DisableLocked();
            status = GetStatus();
        }
        Changed?.Invoke();
        return status;
    }

    void EnableLocked()
    {
        ValidateExecutablePath(_env.ExecutablePath);
        Directory.CreateDirectory(_env.ConfigRoot);
        var entryPath = EntryPathFor(_env);

        switch (_env.Platform)
        {
            case "windows":
            {
                var escapedExe = _env.ExecutablePath.Replace("\"", "\"\"");
                var content = $"CreateObject(\"WScript.Shell\").Run \"\"\"{escapedExe}\"\" serve\", 0, False\r\n";
                WriteAtomic(entryPath, content);
                break;
            }
            case "macos":
            {
                var escapedExe = SecurityElement.Escape(_env.ExecutablePath)
                    ?? throw NodeFailure.Invalid("Executable path cannot be escaped for plist.");
                var plist = $"""
                    <?xml version="1.0" encoding="UTF-8"?>
                    <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                    <plist version="1.0">
                    <dict>
                      <key>Label</key>
                      <string>local.minnex.node</string>
                      <key>ProgramArguments</key>
                      <array>
                        <string>{escapedExe}</string>
                        <string>serve</string>
                      </array>
                      <key>RunAtLoad</key>
                      <true/>
                      <key>KeepAlive</key>
                      <false/>
                    </dict>
                    </plist>
                    """;
                WriteAtomic(entryPath, plist + "\n");
                break;
            }
            case "linux":
            {
                var unit = $"""
                    [Unit]
                    Description=Minnex Node local AI and network service
                    After=network-online.target

                    [Service]
                    Type=simple
                    ExecStart="{_env.ExecutablePath}" serve
                    Restart=on-failure
                    RestartSec=5

                    [Install]
                    WantedBy=default.target
                    """;
                WriteAtomic(entryPath, unit + "\n");
                var wantsDir = Path.Combine(_env.ConfigRoot, "default.target.wants");
                Directory.CreateDirectory(wantsDir);
                var linkPath = LinuxWantsLinkPath(_env);
                if (File.Exists(linkPath)) File.Delete(linkPath);
                try
                {
                    File.CreateSymbolicLink(linkPath, entryPath);
                }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException)
                {
                    // Fallback when symlink creation is restricted by the host filesystem policy.
                    WriteAtomic(linkPath, unit + "\n");
                }
                break;
            }
            default:
                throw NodeFailure.Invalid($"Unsupported autostart platform '{_env.Platform}'.");
        }
    }

    void DisableLocked()
    {
        var entryPath = EntryPathFor(_env);
        if (File.Exists(entryPath)) File.Delete(entryPath);
        if (string.Equals(_env.Platform, "linux", StringComparison.Ordinal))
        {
            var linkPath = LinuxWantsLinkPath(_env);
            if (File.Exists(linkPath) || new FileInfo(linkPath).LinkTarget is not null)
                File.Delete(linkPath);
        }
    }

    static string EntryPathFor(AutostartEnvironment env) => env.Platform switch
    {
        "windows" => Path.Combine(env.ConfigRoot, "MinnexNode.vbs"),
        "macos" => Path.Combine(env.ConfigRoot, "local.minnex.node.plist"),
        "linux" => Path.Combine(env.ConfigRoot, "minnex-node.service"),
        _ => throw NodeFailure.Invalid($"Unsupported autostart platform '{env.Platform}'."),
    };

    static string LinuxWantsLinkPath(AutostartEnvironment env) =>
        Path.Combine(env.ConfigRoot, "default.target.wants", "minnex-node.service");

    static void ValidateExecutablePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw NodeFailure.Invalid("Executable path is required for autostart.", "executablePath");
        if (!Path.IsPathFullyQualified(path))
            throw NodeFailure.Invalid("Executable path for autostart must be absolute.", "executablePath");
        if (path.IndexOfAny(ForbiddenPathChars) >= 0)
            throw NodeFailure.Invalid("Executable path contains forbidden characters.", "executablePath");
    }

    static void WriteAtomic(string destination, string content)
    {
        var tmp = $"{destination}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, destination, overwrite: true);
    }
}
