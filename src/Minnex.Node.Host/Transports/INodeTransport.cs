using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Minnex.Node.Host.Transports;

/// <summary>
/// How clients reach Node. The transport is roadmap Q46, decided on 27 October 2026: the draft
/// uses a per-user named pipe (Windows) or Unix socket (macOS, Linux). Loopback with a token is
/// for development only. Only the transport changes when the decision changes.
/// </summary>
public interface INodeTransport
{
    /// <summary><c>pipe</c>, <c>unix</c>, or <c>loopback</c>.</summary>
    string Kind { get; }

    /// <summary>Adds the listener to Kestrel. Runs before the host is built.</summary>
    void Configure(WebApplicationBuilder builder);

    /// <summary>Adds request checks, if the transport needs them. Runs before the endpoints.</summary>
    void UseChecks(WebApplication app);

    /// <summary>The endpoint for the app record, when the listener is ready.</summary>
    NodeEndpoint Started(WebApplication app);

    /// <summary>Removes what the transport left on disk, for example a socket file.</summary>
    void Stopped();
}

/// <summary>The endpoint in <c>running</c> of the app record: <c>socket</c>, or <c>url</c> and <c>tokenFile</c>.</summary>
public sealed record NodeEndpoint(string? Socket = null, string? Url = null, string? TokenFile = null);

public static class NodeTransports
{
    /// <summary>The transport for these options: loopback with <c>--dev-loopback</c>, else the pipe or the socket of the OS.</summary>
    public static INodeTransport Create(NodeOptions options, NodePaths paths)
    {
        if (options.DevLoopback) return new LoopbackTokenTransport(paths.State, options.Socket);
        if (OperatingSystem.IsWindows()) return new NamedPipeTransport(options.Socket ?? NamedPipeTransport.NewPipeName());
        return new UnixSocketTransport(options.Socket ?? UnixSocketTransport.NewPath(paths.State));
    }

    internal static string ListenAddress(WebApplication app) =>
        app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault()
        ?? throw new InvalidOperationException("Kestrel reported no address.");
}
