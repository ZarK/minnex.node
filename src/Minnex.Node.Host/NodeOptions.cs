namespace Minnex.Node.Host;

/// <summary>The command line of <c>minnex-node</c>.</summary>
public sealed record NodeOptions
{
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Development only: listen on 127.0.0.1, port 0, with a token (<c>--dev-loopback</c>).</summary>
    public bool DevLoopback { get; init; }

    /// <summary>Adds the transport spike endpoints under <c>/spike</c> (<c>--spike</c>).</summary>
    public bool Spike { get; init; }

    /// <summary>
    /// Stop after this time without requests: <c>--idle-timeout-seconds</c>, else <c>idleTimeoutSeconds</c> in
    /// settings.json, else 10 minutes. Zero turns idle exit off.
    /// </summary>
    public TimeSpan IdleTimeout { get; init; } = DefaultIdleTimeout;

    /// <summary>
    /// After <c>POST /v1/drain</c>, Node stops when nothing is held, or after this time (<c>--drain-timeout-seconds</c>,
    /// default 60 seconds).
    /// </summary>
    public TimeSpan DrainTimeout { get; init; } = DefaultDrainTimeout;

    /// <summary>True when the command line set <see cref="IdleTimeout"/>; the flag wins over the settings.</summary>
    public bool IdleTimeoutFromFlag { get; init; }

    /// <summary>These options with the idle timeout of the settings, unless the command line set one.</summary>
    public NodeOptions WithSettings(NodeSettings settings) =>
        IdleTimeoutFromFlag || settings.IdleTimeoutSeconds is not { } seconds
            ? this
            : this with { IdleTimeout = TimeSpan.FromSeconds(seconds) };

    /// <summary>The data folder (<c>--data</c>); see the storage contract for its precedence.</summary>
    public string? Data { get; init; }

    /// <summary>
    /// Development only: another pipe name or socket path (<c>--socket</c>). The Node then takes
    /// a lock (and, with <c>--dev-loopback</c>, a token file) of its own in <c>state</c>, so a test
    /// Node does not meet the Node of the user. Set <c>MINNEX_APPS_DIR</c> too, or it writes the
    /// app record of the user.
    /// </summary>
    public string? Socket { get; init; }

    public bool Help { get; init; }

    /// <summary>Prints the version and exits (<c>--version</c>), for installers and packaging checks.</summary>
    public bool Version { get; init; }

    public const string Usage = """
        Usage: minnex-node [options]
               minnex-node open [options]      (see minnex-node open --help)
               minnex-node packs <command>     (see minnex-node packs --help)
               minnex-node pair [options]      (see minnex-node pair --help)
               minnex-node supervise-upgrade   (see minnex-node supervise-upgrade --help)

        Runs Minnex Node for the current user. It listens on a named pipe with a new
        random name at each start (Windows) or a Unix socket (macOS, Linux), names it
        in the app record node.json, and stops after 10 minutes idle.

        Options:
          --data <dir>                  The data folder (settings). Default ~/Minnex/Node.
          --dev-loopback                Development: listen on 127.0.0.1, port 0, with a token.
          --socket <name-or-path>       Development: another pipe name or socket path, with
                                        its own lock and token. Set MINNEX_APPS_DIR as well.
          --idle-timeout-seconds <n>    Stop after n seconds idle. 0 turns idle exit off.
                                        Default: idleTimeoutSeconds in settings.json, or 600.
          --drain-timeout-seconds <n>   After POST /v1/drain (a newer copy takes over), stop
                                        when nothing is held, or after n seconds. Default 60.
          --spike                       Add the transport spike endpoints under /spike.
          --version                     Show the version.
          --help                        Show this help.
        """;

    /// <summary>Parses the command line. A wrong argument throws <see cref="ArgumentException"/>.</summary>
    public static NodeOptions Parse(IReadOnlyList<string> args)
    {
        var options = new NodeOptions();
        for (var i = 0; i < args.Count; i++)
        {
            // macOS LaunchServices passes -psn_* when launching Minnex Node.app from Finder/Spotlight.
            if (args[i].StartsWith("-psn_", StringComparison.Ordinal))
                continue;
            string Value() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"{args[i]} needs a value.");
            options = args[i] switch
            {
                "--dev-loopback" => options with { DevLoopback = true },
                "--spike" => options with { Spike = true },
                "--data" => options with { Data = Value() },
                "--socket" => options with { Socket = Value() },
                "--idle-timeout-seconds" => options with { IdleTimeout = Seconds(Value()), IdleTimeoutFromFlag = true },
                "--drain-timeout-seconds" => options with { DrainTimeout = Seconds(Value(), "--drain-timeout-seconds") },
                "--help" or "-h" => options with { Help = true },
                "--version" => options with { Version = true },
                _ => throw new ArgumentException($"Unknown argument: {args[i]}"),
            };
        }
        return options;
    }

    static TimeSpan Seconds(string value, string flag = "--idle-timeout-seconds") =>
        int.TryParse(value, out var seconds) && seconds >= 0
            ? TimeSpan.FromSeconds(seconds)
            : throw new ArgumentException($"{flag} must be a whole number of seconds: {value}");
}
