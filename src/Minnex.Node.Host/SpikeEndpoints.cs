using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace Minnex.Node.Host;

/// <summary>
/// Spike W1.7 (a), only with <c>--spike</c>: server-sent events, a WebSocket echo, and a body hash,
/// so <c>tools/transport-spike.mjs</c> can prove each over the pipe or socket. Not part of the API.
/// </summary>
public static class SpikeEndpoints
{
    public static void Map(WebApplication app)
    {
        // GET /spike/sse?count=5&intervalMs=100: count "tick" events, then "done".
        app.MapGet("/spike/sse", async (HttpContext context, int? count, int? intervalMs, TimeProvider time) =>
        {
            var response = context.Response;
            response.ContentType = "text/event-stream";
            response.Headers.CacheControl = "no-cache";
            var n = Math.Clamp(count ?? 5, 1, 1000);
            var wait = TimeSpan.FromMilliseconds(Math.Clamp(intervalMs ?? 100, 0, 10_000));
            for (var i = 1; i <= n; i++)
            {
                var data = JsonSerializer.Serialize(new { n = i, at = time.GetUtcNow().UtcDateTime }, NodeJson.Options);
                await response.WriteAsync($"event: tick\ndata: {data}\n\n", context.RequestAborted);
                await response.Body.FlushAsync(context.RequestAborted);
                if (i < n) await Task.Delay(wait, time, context.RequestAborted);
            }
            await response.WriteAsync("event: done\ndata: {}\n\n", context.RequestAborted);
        });

        // GET /spike/echo: a WebSocket that sends back each message with its type.
        app.MapGet("/spike/echo", async (HttpContext context) =>
        {
            if (!context.WebSockets.IsWebSocketRequest)
            {
                await NodeErrors.Write(context, 400, "invalid_input", "Open /spike/echo as a WebSocket.");
                return;
            }
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, context.RequestAborted);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", context.RequestAborted);
                    return;
                }
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                await socket.SendAsync(message.ToArray(), result.MessageType, true, context.RequestAborted);
                message.SetLength(0);
            }
        });

        // POST /spike/body: reads the whole body and returns its size and SHA-256.
        app.MapPost("/spike/body", async (HttpContext context) =>
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long bytes = 0;
            int read;
            while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                sha.AppendData(buffer, 0, read);
                bytes += read;
            }
            return Results.Json(new { bytes, sha256 = Convert.ToHexStringLower(sha.GetHashAndReset()) }, NodeJson.Options);
        });
    }
}
