using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Minnex.Node.Host.Transports;

/// <summary>
/// HTTP/1.1 on the Unix socket <c>node-&lt;pid&gt;-&lt;8 hex&gt;.sock</c> in the <c>state</c> folder, a new one at each
/// start (<see cref="EndpointFiles"/>), or in a short private folder when that path is too long (<see cref="NewPath(string)"/>).
/// The folder is 0700 and the socket 0600, so only the current user can connect.
/// </summary>
public sealed class UnixSocketTransport(string socketPath) : INodeTransport
{
    public const string Prefix = "node";
    public const string Extension = ".sock";

    /// <summary>The folder for sockets whose path in <c>state</c> is too long, inside a short private folder of the OS.</summary>
    public const string ShortFolderName = "minnex-node";

    /// <summary>
    /// The longest socket path in UTF-8 bytes: the size of <c>sun_path</c> less its closing zero (104 on macOS, 108 on
    /// Linux and Windows).
    /// </summary>
    public static int MaxPathBytes => OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 103 : 107;

    /// <summary>
    /// The socket of a new start in <paramref name="stateDir"/>. When that path is longer than <see cref="MaxPathBytes"/>
    /// (a long home folder), the socket goes into <c>minnex-node</c> in the short private folder of the OS instead:
    /// <c>$TMPDIR</c> on macOS, <c>$XDG_RUNTIME_DIR</c> on Linux (<see cref="ShortPrivateFolder"/>). Clients read the path
    /// from the app record, so they need no change. Throws <see cref="NodePathException"/> when neither fits.
    /// </summary>
    public static string NewPath(string stateDir) => NewPath(stateDir, ShortPrivateFolder);

    internal static string NewPath(string stateDir, Func<string?> shortFolder)
    {
        var name = EndpointFiles.NewName(Prefix, Extension);
        var path = Path.Combine(stateDir, name);
        if (Fits(path)) return path;
        var fallback = shortFolder();
        if (fallback is not null)
        {
            var inShort = Path.Combine(fallback, name);
            if (Fits(inShort)) return inShort;
        }
        throw new NodePathException(
            $"The socket path {path} is longer than {MaxPathBytes} bytes, the limit of the OS, and no short private folder can take it " +
            (OperatingSystem.IsMacOS() ? "(TMPDIR is unset, too long, or open to other accounts)." : "(XDG_RUNTIME_DIR is unset, too long, or open to other accounts).") +
            " Use a shorter home folder.");
    }

    static bool Fits(string path) => System.Text.Encoding.UTF8.GetByteCount(path) <= MaxPathBytes;

    /// <summary>
    /// <c>minnex-node</c> (mode 0700) in <c>$TMPDIR</c> on macOS or <c>$XDG_RUNTIME_DIR</c> on Linux, or null. The parent
    /// must be an absolute folder, not a link, that only this account can open (no group or other bits), as the OS
    /// makes them; anything else is refused, so another account can never take or watch the socket name.
    /// </summary>
    public static string? ShortPrivateFolder()
    {
        if (OperatingSystem.IsWindows()) return null;
        var parent = Environment.GetEnvironmentVariable(OperatingSystem.IsMacOS() ? "TMPDIR" : "XDG_RUNTIME_DIR");
        return PrivateSubfolder(parent);
    }

    internal static string? PrivateSubfolder(string? parent)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(parent) || !Path.IsPathRooted(parent)) return null;
        const UnixFileMode Others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        try
        {
            var parentInfo = new DirectoryInfo(Path.TrimEndingDirectorySeparator(parent));
            if (!parentInfo.Exists || parentInfo.LinkTarget is not null || (parentInfo.UnixFileMode & Others) != 0) return null;
            var folder = Path.Combine(parentInfo.FullName, ShortFolderName);
            var info = Directory.CreateDirectory(folder, Private);
            if (info.LinkTarget is not null) return null;
            File.SetUnixFileMode(folder, Private);
            return folder;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public string Kind => "unix";

    public string SocketPath { get; } = socketPath;

    public void Configure(WebApplicationBuilder builder)
    {
        // The sockets of Nodes that are gone are stale. A draining Node still lives, and keeps its socket.
        if (Path.GetDirectoryName(SocketPath) is { Length: > 0 } folder) EndpointFiles.RemoveStale(folder, Prefix, Extension);
        // A file at this path is stale: the name is new at each start, or a given --socket of a test Node.
        if (File.Exists(SocketPath)) File.Delete(SocketPath);
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.ListenUnixSocket(SocketPath, listen => listen.Protocols = HttpProtocols.Http1));
    }

    public void UseChecks(WebApplication app) { }

    public NodeEndpoint Started(WebApplication app)
    {
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        return new(Socket: SocketPath);
    }

    public void Stopped()
    {
        try { File.Delete(SocketPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
