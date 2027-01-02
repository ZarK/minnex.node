using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Node.Host.Network;

/// <summary>
/// Implements <c>minnex-node pair</c>: connects to the running local Minnex.Node via its app record,
/// opens a 10-minute SPAKE2 pairing window, and prints the computer name, gateway URL, 8-character code,
/// and scannable ASCII QR code.
/// </summary>
public static class PairCommand
{
    public const string Usage = """
        Usage: minnex-node pair [options]

        Opens a 10-minute SPAKE2 pairing session on the running local Minnex Node
        and prints the pairing URL, 8-character code, and ASCII QR code.

        Options:
          --allow-compute          Allow paired computers to run AI jobs here.
          --computer-name <name>   Set the human-friendly name for this Node.
          --data <dir>             The data folder of Minnex Node.
          --ttl <seconds>          Pairing window length in seconds (default 600, max 1800).
          --json                   Print the pairing session as JSON.
          --help                   Show this help.
        """;

    public static async Task<int> Run(
        string[] args,
        TextWriter? stdout = null,
        TextWriter? stderr = null,
        Func<string, string?>? env = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;

        string? data = null;
        int? ttlSeconds = null;
        var jsonOutput = false;
        var allowCompute = false;
        string? computerName = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--help" or "-h":
                    stdout.WriteLine(Usage);
                    return 0;
                case "--json":
                    jsonOutput = true;
                    break;
                case "--allow-compute":
                    allowCompute = true;
                    break;
                case "--computer-name":
                    if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                    {
                        stderr.WriteLine("--computer-name needs a non-empty name.");
                        return 2;
                    }
                    computerName = args[++i].Trim();
                    if (computerName.Length > 120 || computerName.Any(char.IsControl))
                    {
                        stderr.WriteLine("--computer-name must be 1 to 120 printable characters.");
                        return 2;
                    }
                    break;
                case "--data":
                    if (i + 1 >= args.Length) { stderr.WriteLine("--data needs a value."); return 2; }
                    data = args[++i];
                    break;
                case "--ttl":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out var secs) || secs <= 0 || secs > 1800)
                    {
                        stderr.WriteLine("--ttl must be a whole number of seconds between 1 and 1800.");
                        return 2;
                    }
                    ttlSeconds = secs;
                    break;
                default:
                    stderr.WriteLine($"Unknown argument: {args[i]}");
                    stderr.WriteLine(Usage);
                    return 2;
            }
        }

        NodePaths paths;
        try
        {
            paths = env is null
                ? NodePaths.Resolve(data)
                : NodePaths.Resolve(NodePaths.CurrentPlatform, env, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), data);
        }
        catch (NodePathException e) { stderr.WriteLine(e.Message); return 1; }

        Tjalve.Minnex.Storage.Surfaces.AppRecord? record;
        try { record = Tjalve.Minnex.Storage.Surfaces.AppRecord.Read(NodePaths.AppId, paths.Apps); }
        catch (SurfaceException e) { stderr.WriteLine(e.Message); return 1; }

        if (record?.Running is null)
        {
            stderr.WriteLine("Minnex Node is not running. Start minnex-node first, then run 'minnex-node pair'.");
            return 1;
        }

        try
        {
            using var client = CreateLocalClient(record.Running, out var baseUri, out var bearerToken);
            if (allowCompute || computerName is not null)
            {
                using var settingsReq = new HttpRequestMessage(HttpMethod.Put, new Uri(baseUri, "/v1/network/settings"))
                {
                    Version = client.DefaultRequestVersion,
                    VersionPolicy = client.DefaultVersionPolicy,
                };
                if (bearerToken is not null)
                    settingsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
                var settingsUpdate = new NetworkSettingsUpdate(
                    RemoteCompute: allowCompute ? true : null,
                    ComputerName: computerName);
                settingsReq.Content = new StringContent(
                    JsonSerializer.Serialize(settingsUpdate, NodeJson.Options),
                    Encoding.UTF8,
                    "application/json");
                using var settingsResp = await client.SendAsync(settingsReq);
                if (!settingsResp.IsSuccessStatusCode)
                {
                    var errText = await settingsResp.Content.ReadAsStringAsync();
                    stderr.WriteLine($"Failed to update network settings ({(int)settingsResp.StatusCode}): {errText}");
                    return 1;
                }
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "/v1/network/pair"))
            {
                Version = client.DefaultRequestVersion,
                VersionPolicy = client.DefaultVersionPolicy,
            };
            if (bearerToken is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
            var body = ttlSeconds is { } t
                ? JsonSerializer.Serialize(new { ttlSeconds = t, enableRemoteCompute = allowCompute })
                : JsonSerializer.Serialize(new { enableRemoteCompute = allowCompute });
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");

            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
            {
                stderr.WriteLine($"Pairing failed ({(int)response.StatusCode}): {text}");
                return 1;
            }

            var session = JsonSerializer.Deserialize<PairSessionResponse>(text, NodeJson.Options);
            if (session is null)
            {
                stderr.WriteLine("Minnex Node returned an empty pairing response.");
                return 1;
            }

            if (jsonOutput)
            {
                stdout.WriteLine(JsonSerializer.Serialize(session, NodeJson.Indented));
            }
            else
            {
                stdout.Write(FormatHuman(session));
            }
            return 0;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or SocketException or JsonException or OperationCanceledException)
        {
            stderr.WriteLine(e is OperationCanceledException
                ? "Could not reach Minnex Node: the request timed out."
                : $"Could not reach Minnex Node: {e.Message}");
            return 1;
        }
    }

    public static string FormatHuman(PairSessionResponse session)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Computer name: {session.ComputerName}");
        sb.AppendLine($"Gateway URL:   {session.GatewayUrl}");
        sb.AppendLine($"Pairing URL:   {session.PairUrl}");
        sb.AppendLine($"Pairing code:  {session.Code}");
        sb.AppendLine($"Expires (UTC): {session.ExpiresAt:yyyy-MM-ddTHH:mm:ssZ}");
        sb.AppendLine($"TLS mode:      {session.TlsMode}");
        sb.AppendLine($"Remote AI:     {(session.RemoteCompute ? "enabled" : "disabled")}");
        if (!session.RemoteCompute)
        {
            sb.AppendLine("Note: Pass --allow-compute (or enable it in 'minnex-node open') to run AI jobs for other computers.");
        }
        sb.AppendLine();
        sb.Append(session.QrAscii);
        return sb.ToString();
    }

    /// <summary>
    /// Options for the local control pipe. On Windows, <see cref="PipeOptions.CurrentUserOnly"/> makes the client refuse a
    /// pipe server that another user created (pipe-squatting), so the pairing code is never handed to a foreign process.
    /// </summary>
    public static PipeOptions LocalPipeOptions =>
        OperatingSystem.IsWindows() ? PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly : PipeOptions.Asynchronous;

    static HttpClient CreateLocalClient(RunningInfo running, out Uri baseUri, out string? bearerToken)
    {
        bearerToken = null;
        if (!string.IsNullOrEmpty(running.Url))
        {
            baseUri = new Uri(running.Url);
            if (!string.IsNullOrEmpty(running.TokenFile) && File.Exists(running.TokenFile))
                bearerToken = File.ReadAllText(running.TokenFile).Trim();
            return new HttpClient(new SocketsHttpHandler { EnableMultipleHttp2Connections = true })
            {
                Timeout = TimeSpan.FromSeconds(15),
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
        }

        if (string.IsNullOrEmpty(running.Socket))
            throw new IOException("Minnex Node app record has neither socket nor url.");

        var socket = running.Socket;
        baseUri = new Uri("http://localhost");
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                if (socket.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase))
                {
                    var pipeName = socket[@"\\.\pipe\".Length..];
                    var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, LocalPipeOptions);
                    await pipe.ConnectAsync(ct);
                    return pipe;
                }
                var unix = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await unix.ConnectAsync(new UnixDomainSocketEndPoint(socket), ct);
                    return new NetworkStream(unix, ownsSocket: true);
                }
                catch
                {
                    unix.Dispose();
                    throw;
                }
            },
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
    }
}
