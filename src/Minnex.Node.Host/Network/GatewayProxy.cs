using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Node.Host.Network;

/// <summary>Verified zero-trust gateway headers injected onto loopback app upstream requests (Spec §3.5).</summary>
public sealed record GatewayForwardMetadata(
    string DeviceId,
    string GrantMode = "view",
    string? LibraryId = null,
    long ShareGeneration = 1,
    long DeviceGeneration = 1);

/// <summary>
/// Reverse proxy forwarding authenticated gateway requests under <c>/&lt;app&gt;/</c> (and <c>/</c> for <c>home</c>)
/// to the local app's loopback HTTP endpoint registered in <c>&lt;apps&gt;/&lt;app&gt;.json</c>.
/// Strips all client-supplied <c>X-Minnex-*</c> and <c>X-Forwarded-*</c> headers and injects verified gateway scope
/// and generation headers while tracking active streams in <see cref="WorkAdmissionTracker"/> and honoring
/// <see cref="SecurityCancellationHub"/> aborts.
/// </summary>
public sealed class GatewayProxy : IDisposable
{
    static readonly HashSet<string> HopByHopHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection", "Keep-Alive", "Proxy-Authenticate", "Proxy-Authorization",
        "TE", "Trailer", "Transfer-Encoding", "Upgrade", "Host",
    };

    const int MaxRetryBufferBytes = 64 * 1024;

    readonly string _appsDir;
    readonly HttpClient _http;
    readonly Func<string, CancellationToken, Task<bool>>? _startOnDemand;
    readonly Func<int, string, bool> _isProcessAlive;

    public GatewayProxy(
        string appsDir,
        Func<string, CancellationToken, Task<bool>>? startOnDemand = null,
        Func<int, string, bool>? isProcessAlive = null)
    {
        _appsDir = appsDir;
        _startOnDemand = startOnDemand;
        _isProcessAlive = isProcessAlive ?? MinnexStorage.ProcessCanHaveWritten;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            EnableMultipleHttp2Connections = true,
        };
        _http = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
    }

    public void Dispose() => _http.Dispose();

    /// <summary>
    /// Parses a gateway request path into (<c>appId</c>, <c>forwardedPath</c>).
    /// Rejects double slashes, parent-directory traversal, and unknown app ids.
    /// </summary>
    public static (string? AppId, string? SubPath, string? Error) ParseRoute(string rawPath)
    {
        if (string.IsNullOrEmpty(rawPath) || !rawPath.StartsWith('/'))
            return (null, null, "Request path must start with '/'.");
        if (rawPath.Contains("//", StringComparison.Ordinal) || rawPath.Contains('\\', StringComparison.Ordinal))
            return (null, null, "Request path must not contain empty segments or backslashes.");

        var segments = rawPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            var decoded = Uri.UnescapeDataString(seg);
            if (decoded is "." or ".." || decoded.Contains('/', StringComparison.Ordinal) || decoded.Contains('\\', StringComparison.Ordinal))
                return (null, null, "Request path must not contain traversal segments.");
        }

        if (segments.Length == 0)
            return ("home", "/", null);

        var first = segments[0];
        if (!MinnexApps.IsAppId(first))
            return (null, null, $"Unknown app route '/{first}/'.");

        var rest = segments.Length == 1 ? "/" : "/" + string.Join('/', segments.Skip(1));
        if (rawPath.Length > 1 && rawPath.EndsWith('/') && !rest.EndsWith('/'))
            rest += "/";
        return (first, rest, null);
    }

    /// <summary>Lists installed app ids discovered in <c>&lt;apps&gt;/*.json</c>.</summary>
    public IReadOnlyList<string> DiscoverAvailableApps()
    {
        if (!Directory.Exists(_appsDir)) return [];
        var result = new List<string>();
        foreach (var file in Directory.EnumerateFiles(_appsDir, "*.json"))
        {
            var app = Path.GetFileNameWithoutExtension(file);
            if (!MinnexApps.IsAppId(app) || app == "node") continue;
            try
            {
                _ = Tjalve.Minnex.Storage.Surfaces.AppRecord.Read(app, _appsDir);
                result.Add(app);
            }
            catch (SurfaceException) { }
            catch (IOException) { }
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    public Task ForwardAsync(
        HttpContext context,
        string appId,
        string subPath,
        CancellationToken ct,
        string? pairedDeviceId = null) =>
        ForwardAsync(
            context,
            appId,
            subPath,
            ct,
            new GatewayForwardMetadata(pairedDeviceId ?? ""),
            workTracker: null);

    public async Task ForwardAsync(
        HttpContext context,
        string appId,
        string subPath,
        CancellationToken ct,
        GatewayForwardMetadata metadata,
        WorkAdmissionTracker? workTracker = null)
    {
        using var streamWork = workTracker?.Track(WorkKind.GatewayStream, out _);

        Tjalve.Minnex.Storage.Surfaces.AppRecord? record;
        try
        {
            record = Tjalve.Minnex.Storage.Surfaces.AppRecord.Read(appId, _appsDir);
        }
        catch (SurfaceException e)
        {
            await NodeErrors.Write(context, 400, "invalid_input", e.Message);
            return;
        }

        if (record is null)
        {
            await NodeErrors.Write(context, 404, "app_not_installed", $"Minnex app '{appId}' is not installed on this computer.");
            return;
        }

        var attemptedStart = false;
        if (record.Running?.Url is null && _startOnDemand is not null)
        {
            attemptedStart = true;
            if (await _startOnDemand(appId, ct))
                record = TryReadRecord(_appsDir, appId);
        }

        if (record?.Running?.Url is null)
        {
            await WriteAppUnavailableAsync(context, appId, attemptedStart);
            return;
        }

        var bodyDetection = context.Features.Get<IHttpRequestBodyDetectionFeature>();
        var hasBody = context.Request.ContentLength > 0
            || context.Request.Headers.TransferEncoding.Count > 0
            || (context.Request.ContentLength is null && bodyDetection?.CanHaveBody == true);

        byte[]? bufferedBody = null;
        if (hasBody && context.Request.ContentLength is > 0 and <= MaxRetryBufferBytes)
        {
            using var buffer = new MemoryStream((int)context.Request.ContentLength.Value);
            await context.Request.Body.CopyToAsync(buffer, ct);
            bufferedBody = buffer.ToArray();
        }
        var canRetry = !hasBody || bufferedBody is not null;

        HttpResponseMessage? response = null;
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var running = record?.Running;
                if (running?.Url is null)
                {
                    await WriteAppUnavailableAsync(context, appId, attemptedStart);
                    return;
                }

                if (!Uri.TryCreate(running.Url, UriKind.Absolute, out var baseUri)
                    || !string.Equals(baseUri.Scheme, "http", StringComparison.OrdinalIgnoreCase)
                    || !IsLoopbackHost(baseUri.Host))
                {
                    await NodeErrors.Write(context, 502, "invalid_backend", $"App '{appId}' does not advertise a valid loopback HTTP URL.");
                    return;
                }

                var currentUrl = running.Url;
                var currentTokenFile = running.TokenFile;
                var (localToken, tokenReadError) = await TryReadLaunchTokenAsync(currentTokenFile, ct);
                if (tokenReadError is not null)
                {
                    if (attempt == 0 && canRetry)
                    {
                        var refreshed = await TryRecoverAfterTokenReadFailureAsync(appId, ct);
                        if (refreshed is not null)
                        {
                            record = refreshed;
                            continue;
                        }
                    }
                    Console.Error.WriteLine($"[gateway] failed to read launch token for '{appId}' ({tokenReadError.GetType().Name}): {tokenReadError.Message}");
                    await NodeErrors.Write(
                        context,
                        502,
                        "bad_gateway",
                        $"Could not read the local launch token for '{appId}'.",
                        $"Restart '{appId}' on the host and try again.");
                    return;
                }

                using var upstream = BuildUpstreamRequest(context, appId, subPath, baseUri, localToken, metadata, hasBody, bufferedBody);
                try
                {
                    response = await _http.SendAsync(upstream, HttpCompletionOption.ResponseHeadersRead, ct);
                }
                catch (HttpRequestException)
                {
                    if (attempt == 0 && canRetry)
                    {
                        var (refreshed, triedStart) = await TryRecoverAfterConnectionFailureAsync(appId, currentUrl, ct);
                        attemptedStart |= triedStart;
                        if (refreshed is not null)
                        {
                            record = refreshed;
                            continue;
                        }
                        var latest = TryReadRecord(_appsDir, appId);
                        if (latest is not null && latest.Running?.Url is null)
                        {
                            await WriteAppUnavailableAsync(context, appId, attemptedStart);
                            return;
                        }
                    }
                    await NodeErrors.Write(context, 502, "bad_gateway", $"Could not reach local app '{appId}'.");
                    return;
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && canRetry)
                {
                    var (refreshed, triedStart) = await TryRecoverAfterUnauthorizedAsync(appId, currentUrl, currentTokenFile, localToken, ct);
                    attemptedStart |= triedStart;
                    if (refreshed is not null)
                    {
                        response.Dispose();
                        response = null;
                        record = refreshed;
                        continue;
                    }
                }

                break;
            }

            if (response is null)
            {
                await NodeErrors.Write(context, 502, "bad_gateway", $"Could not reach local app '{appId}'.");
                return;
            }

            using (response)
            {
                context.Response.StatusCode = (int)response.StatusCode;
                foreach (var header in response.Headers)
                {
                    if (HopByHopHeaders.Contains(header.Key))
                        continue;
                    if (string.Equals(header.Key, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                        context.Response.Headers.Append("Set-Cookie", header.Value.ToArray());
                    else
                        context.Response.Headers[header.Key] = header.Value.ToArray();
                }
                foreach (var header in response.Content.Headers)
                {
                    if (!HopByHopHeaders.Contains(header.Key))
                        context.Response.Headers[header.Key] = header.Value.ToArray();
                }

                var isSse = response.Content.Headers.ContentType?.MediaType is { } media
                    && string.Equals(media, "text/event-stream", StringComparison.OrdinalIgnoreCase);

                await using var bodyStream = await response.Content.ReadAsStreamAsync(ct);
                if (isSse)
                {
                    context.Response.Headers.CacheControl = "no-cache";
                    await context.Response.Body.FlushAsync(ct);
                    var buffer = new byte[4096];
                    while (true)
                    {
                        var read = await bodyStream.ReadAsync(buffer, ct);
                        if (read == 0) break;
                        await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                        await context.Response.Body.FlushAsync(ct);
                    }
                }
                else
                {
                    await bodyStream.CopyToAsync(context.Response.Body, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Security revocation or share disable aborted an active stream or in-flight request.
            if (!context.RequestAborted.IsCancellationRequested)
            {
                if (!context.Response.HasStarted)
                {
                    await NodeErrors.Write(context, 403, "access_revoked", "Access to this shared app or session was revoked.");
                }
                else
                {
                    context.Abort();
                }
            }
        }
    }

    static Task WriteAppUnavailableAsync(HttpContext context, string appId, bool attemptedStart) =>
        attemptedStart
            ? NodeErrors.Write(
                context,
                503,
                "app_unavailable",
                $"Minnex app '{appId}' could not be started on demand.",
                $"Start '{appId}' directly on the host and try again.")
            : NodeErrors.Write(context, 503, "app_unavailable", $"Minnex app '{appId}' is not currently running.");

    async Task<(Tjalve.Minnex.Storage.Surfaces.AppRecord? Record, bool AttemptedStart)> TryRecoverAfterConnectionFailureAsync(
        string appId,
        string failedUrl,
        CancellationToken ct)
    {
        var fresh = TryReadRecord(_appsDir, appId);
        if (fresh?.Running?.Url is { } freshUrl
            && !string.Equals(freshUrl, failedUrl, StringComparison.Ordinal)
            && _isProcessAlive(fresh.Running.Pid, fresh.Running.StartedAt))
        {
            return (fresh, false);
        }

        if (_startOnDemand is not null)
        {
            if (await _startOnDemand(appId, ct))
            {
                var reloaded = TryReadRecord(_appsDir, appId);
                if (reloaded?.Running?.Url is not null)
                    return (reloaded, true);
            }
            return (null, true);
        }

        return (null, false);
    }

    async Task<Tjalve.Minnex.Storage.Surfaces.AppRecord?> TryRecoverAfterTokenReadFailureAsync(
        string appId,
        CancellationToken ct)
    {
        var fresh = TryReadRecord(_appsDir, appId);
        if (fresh?.Running?.Url is not null && _isProcessAlive(fresh.Running.Pid, fresh.Running.StartedAt))
        {
            var (_, retryErr) = await TryReadLaunchTokenAsync(fresh.Running.TokenFile, ct);
            if (retryErr is null)
                return fresh;
            return null;
        }

        if (_startOnDemand is not null && await _startOnDemand(appId, ct))
        {
            var reloaded = TryReadRecord(_appsDir, appId);
            if (reloaded?.Running?.Url is not null)
                return reloaded;
        }

        return null;
    }

    async Task<(Tjalve.Minnex.Storage.Surfaces.AppRecord? Record, bool AttemptedStart)> TryRecoverAfterUnauthorizedAsync(
        string appId,
        string previousUrl,
        string? previousTokenFile,
        string? previousToken,
        CancellationToken ct)
    {
        var fresh = TryReadRecord(_appsDir, appId);
        if (fresh?.Running?.Url is { } freshUrl)
        {
            var (freshToken, freshErr) = await TryReadLaunchTokenAsync(fresh.Running.TokenFile, ct);
            if (freshErr is null
                && (!string.Equals(freshUrl, previousUrl, StringComparison.Ordinal)
                    || !string.Equals(fresh.Running.TokenFile, previousTokenFile, StringComparison.Ordinal)
                    || !string.Equals(freshToken, previousToken, StringComparison.Ordinal)))
            {
                return (fresh, false);
            }

            if (!_isProcessAlive(fresh.Running.Pid, fresh.Running.StartedAt) && _startOnDemand is not null)
            {
                if (await _startOnDemand(appId, ct))
                {
                    var reloaded = TryReadRecord(_appsDir, appId);
                    if (reloaded?.Running?.Url is not null)
                        return (reloaded, true);
                }
                return (null, true);
            }
            return (null, false);
        }

        if (fresh is not null && _startOnDemand is not null)
        {
            if (await _startOnDemand(appId, ct))
            {
                var reloaded = TryReadRecord(_appsDir, appId);
                if (reloaded?.Running?.Url is not null)
                    return (reloaded, true);
            }
            return (null, true);
        }

        return (null, false);
    }

    internal static Tjalve.Minnex.Storage.Surfaces.AppRecord? TryReadRecord(string appsDir, string appId)
    {
        try
        {
            return Tjalve.Minnex.Storage.Surfaces.AppRecord.Read(appId, appsDir);
        }
        catch (Exception ex) when (ex is SurfaceException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static async Task<(string? Token, Exception? ReadError)> TryReadLaunchTokenAsync(string? tokenFile, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tokenFile) || !File.Exists(tokenFile)) return (null, null);
        try
        {
            var token = (await File.ReadAllTextAsync(tokenFile, ct)).Trim();
            return (token.Length > 0 ? token : null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, ex);
        }
    }

    HttpRequestMessage BuildUpstreamRequest(
        HttpContext context,
        string appId,
        string subPath,
        Uri baseUri,
        string? localToken,
        GatewayForwardMetadata metadata,
        bool hasBody,
        byte[]? bufferedBody)
    {
        var query = context.Request.QueryString.HasValue ? context.Request.QueryString.Value : "";
        var targetUri = new Uri(baseUri, subPath + query);

        var upstream = new HttpRequestMessage(new HttpMethod(context.Request.Method), targetUri)
        {
            Version = _http.DefaultRequestVersion,
            VersionPolicy = _http.DefaultVersionPolicy,
        };
        upstream.Headers.Host = $"{baseUri.Host}:{baseUri.Port}";
        upstream.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", $"/{appId}");
        upstream.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        if (!string.IsNullOrWhiteSpace(context.Request.Host.Value))
            upstream.Headers.TryAddWithoutValidation("X-Forwarded-Host", context.Request.Host.Value);

        if (!string.IsNullOrWhiteSpace(metadata.DeviceId))
        {
            upstream.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Device", metadata.DeviceId);
            upstream.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Grant-Mode", metadata.GrantMode);
            if (!string.IsNullOrWhiteSpace(metadata.LibraryId))
                upstream.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Library", metadata.LibraryId);
            upstream.Headers.TryAddWithoutValidation(
                "X-Minnex-Gateway-Share-Generation",
                metadata.ShareGeneration.ToString(CultureInfo.InvariantCulture));
            upstream.Headers.TryAddWithoutValidation(
                "X-Minnex-Gateway-Device-Generation",
                metadata.DeviceGeneration.ToString(CultureInfo.InvariantCulture));
        }

        // Attach the local app's launch token from its app record (never forward the paired device token).
        if (!string.IsNullOrEmpty(localToken))
            upstream.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localToken);

        if (hasBody)
        {
            upstream.Content = bufferedBody is not null
                ? new ByteArrayContent(bufferedBody)
                : new StreamContent(context.Request.Body);
        }

        foreach (var header in context.Request.Headers)
        {
            if (HopByHopHeaders.Contains(header.Key)
                || string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase)
                || string.Equals(header.Key, "Cookie", StringComparison.OrdinalIgnoreCase)
                || (bufferedBody is not null && string.Equals(header.Key, "Content-Length", StringComparison.OrdinalIgnoreCase))
                || header.Key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
                || header.Key.StartsWith("X-Minnex-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!upstream.Headers.TryAddWithoutValidation(header.Key, (IEnumerable<string>)header.Value) && hasBody && upstream.Content is not null)
            {
                upstream.Content.Headers.TryAddWithoutValidation(header.Key, (IEnumerable<string>)header.Value);
            }
        }

        return upstream;
    }

    internal static bool IsLoopbackHost(string host) =>
        string.Equals(host, "127.0.0.1", StringComparison.Ordinal)
        || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, "::1", StringComparison.Ordinal);
}
