using Microsoft.AspNetCore.Connections;
using Minnex.Node.Host.Transports;

namespace Minnex.Node.Host;

/// <summary>
/// Starts the host. When the listener address is in use (on Windows: a pipe of that name exists),
/// it builds the host again on a new transport, at most <see cref="Attempts"/> times (node-api.md, Transport).
/// </summary>
public static class NodeLauncher
{
    public const int Attempts = 3;

    /// <summary>A started host and its transport.</summary>
    public sealed record Started(WebApplication App, INodeTransport Transport);

    /// <summary>
    /// Starts the host on the first transport whose address is free. Throws <see cref="AddressInUseException"/>
    /// after <see cref="Attempts"/> tries, or at once when <paramref name="canRetry"/> is false (a fixed name).
    /// </summary>
    public static async Task<Started> StartAsync(
        Func<INodeTransport> transport,
        Func<INodeTransport, WebApplication> build,
        bool canRetry = true,
        Action<string>? log = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            var t = transport();
            var app = build(t);
            try
            {
                await app.StartAsync();
                return new Started(app, t);
            }
            catch (Exception e) when (InUse(e) is { } inUse)
            {
                await app.DisposeAsync();
                if (!canRetry || attempt >= Attempts) throw inUse;
                log?.Invoke($"The address of try {attempt} is in use ({inUse.Message}); Node tries a new name.");
            }
        }
    }

    static AddressInUseException? InUse(Exception e) => e switch
    {
        AddressInUseException a => a,
        { InnerException: AddressInUseException a } => a,
        _ => null,
    };
}
