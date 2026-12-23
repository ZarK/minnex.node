using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Minnex.Node.Host.Transports;

/// <summary>
/// Development only (<c>--dev-loopback</c>): HTTP on 127.0.0.1, port 0, with a new token at each
/// launch and the request checks of the surfaces contract (Host, token, Origin, content type).
/// <c>/health</c> needs no token.
/// </summary>
public sealed class LoopbackTokenTransport(string stateDir, string? socket = null) : INodeTransport
{
    public const string Prefix = "token";

    public string Kind => "loopback";

    /// <summary>
    /// <c>token-&lt;pid&gt;-&lt;8 hex&gt;</c>, new at each start, so a draining Node keeps its token file while the newer copy
    /// writes its own (<see cref="EndpointFiles"/>). A test Node adds the hash of its <c>--socket</c>.
    /// </summary>
    public string TokenFile { get; } = Path.Combine(stateDir, NodePaths.InstanceFile(EndpointFiles.NewName(Prefix), socket));

    public string Token { get; } = Base64Url(RandomNumberGenerator.GetBytes(32));

    public void Configure(WebApplicationBuilder builder)
    {
        // The token file comes first; the app record follows when the listener is ready.
        EndpointFiles.RemoveStale(Path.GetDirectoryName(TokenFile)!, Prefix);
        WriteToken();
        builder.WebHost.ConfigureKestrel(kestrel =>
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1));
    }

    public void UseChecks(WebApplication app) => app.Use(async (context, next) =>
    {
        if (Check(context.Request, context.Connection.LocalPort) is { } failure)
        {
            await NodeErrors.Write(context, failure.Status, failure.Code, failure.Message);
            return;
        }
        await next();
    });

    public NodeEndpoint Started(WebApplication app)
    {
        var address = new Uri(NodeTransports.ListenAddress(app));
        return new(Url: $"http://127.0.0.1:{address.Port}", TokenFile: TokenFile);
    }

    public void Stopped()
    {
        try { File.Delete(TokenFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    internal sealed record Failure(int Status, string Code, string Message);

    /// <summary>The checks in the order of the surfaces contract. The first that fails gives the response.</summary>
    internal Failure? Check(HttpRequest request, int port)
    {
        var host = request.Host.Value;
        if (host != $"127.0.0.1:{port}" && host != $"localhost:{port}")
            return new(421, "invalid_host", "The Host header must be 127.0.0.1 or localhost with the port of Node.");

        if (request.Path != "/health")
        {
            var expected = Encoding.UTF8.GetBytes($"Bearer {Token}");
            var given = Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString());
            if (!CryptographicOperations.FixedTimeEquals(expected, given))
                return new(401, "unauthorized", "Send the token of this launch as Authorization: Bearer <token>.");
        }

        var origin = request.Headers.Origin.ToString();
        if (origin.Length > 0 && origin != $"http://{host}")
            return new(403, "invalid_origin", "The Origin header must be the origin of Node.");

        var hasBody = request.ContentLength > 0 || request.Headers.TransferEncoding.Count > 0;
        if (hasBody && request.Path != "/v1/uploads" && !request.Path.StartsWithSegments("/spike")
            && !(request.ContentType ?? "").StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            return new(415, "unsupported_media_type", "A request body must be application/json.");

        return null;
    }

    void WriteToken()
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(TokenFile, options);
        file.Write(Encoding.UTF8.GetBytes(Token));
    }

    static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
