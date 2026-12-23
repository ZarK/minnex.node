using Tjalve.Minnex.Storage;

namespace Minnex.Node.Client;

/// <summary>
/// The folders that the client reads: <c>apps</c> (app records) and the <c>state</c> folder of a service (its launch
/// lock), from Tjalve.Minnex.Storage (contracts/storage.md), and <c>services</c> (installed copies of the shared services,
/// contracts/surfaces.md, Service launcher).
/// </summary>
public sealed record MinnexFolders(string Apps, string State, string Services)
{
    /// <summary>The folders of <paramref name="app"/> for this process: real environment, home folder, and OS.</summary>
    public static MinnexFolders For(string app) =>
        For(app, MinnexStorage.CurrentPlatform, MinnexStorage.CurrentEnvironment(), MinnexStorage.CurrentHome());

    /// <summary>The folders of <paramref name="app"/> for the given OS, environment and home folder, and nothing else.</summary>
    public static MinnexFolders For(string app, string platform, IReadOnlyDictionary<string, string?> env, string home)
    {
        var paths = MinnexStorage.Paths(new MinnexPathsInput { App = app, Platform = platform, Env = env, Home = home });
        return new MinnexFolders(paths.Apps, paths.State, ServicesFolder(platform, name => env.TryGetValue(name, out var v) ? v : null, home));
    }

    /// <summary>
    /// The services folder: Windows <c>%LOCALAPPDATA%\Minnex\Services</c>, macOS
    /// <c>~/Library/Application Support/Minnex/Services</c>, Linux <c>$XDG_DATA_HOME/minnex/services</c>.
    /// <c>MINNEX_SERVICES_DIR</c> overrides it and must be absolute.
    /// </summary>
    public static string ServicesFolder(string platform, Func<string, string?> env, string home)
    {
        var windows = platform == "win32";
        var separator = windows ? '\\' : '/';
        string? Var(string name) => env(name) is { Length: > 0 } v ? v : null;
        bool IsAbsolute(string p) => windows
            ? p.Length >= 3 && char.IsAsciiLetter(p[0]) && p[1] == ':' && (p[2] == '\\' || p[2] == '/') || p.StartsWith(@"\\", StringComparison.Ordinal)
            : p.StartsWith('/');
        string Join(params string[] parts) =>
            string.Join(separator, parts.Select((p, i) => i == 0 ? p.TrimEnd('\\', '/') : p.Trim('\\', '/')));
        if (Var("MINNEX_SERVICES_DIR") is { } dir)
            return IsAbsolute(dir) ? dir : throw new ArgumentException($"MINNEX_SERVICES_DIR must be an absolute path: {dir}");
        if (windows) return Join(Var("LOCALAPPDATA") is { } local && IsAbsolute(local) ? local : Join(home, "AppData", "Local"), "Minnex", "Services");
        if (platform == "darwin") return Join(home, "Library", "Application Support", "Minnex", "Services");
        return Join(Var("XDG_DATA_HOME") is { } xdg && IsAbsolute(xdg) ? xdg : Join(home, ".local", "share"), "minnex", "services");
    }
}
