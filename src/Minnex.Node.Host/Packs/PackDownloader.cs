using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Packs;

/// <summary>
/// Downloads the files of a pack from their pinned upstream URLs (packs contract, Install, steps 3 and 4). A file
/// downloads into <c>&lt;path&gt;.part</c>, and an interrupted download continues with an HTTP range request. A file
/// with <c>parts</c> downloads each part in order into the same <c>.part</c> file. Then the bytes and the SHA-256 of
/// the file (and of each part) are checked. A file that does not match is removed and downloaded again one time; a
/// second mismatch stops the install.
/// </summary>
public sealed class PackDownloader(HttpClient http)
{
    const int BufferBytes = 1 << 20;
    public const long ParallelThresholdBytes = 16L * 1024 * 1024;
    public const int ParallelConnections = 4;
    static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The HTTP client for downloads: redirects followed (Hugging Face sends files from its CDN), no overall timeout.</summary>
    public static HttpClient CreateClient(string version)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            ConnectTimeout = TimeSpan.FromSeconds(30),
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            EnableMultipleHttp2Connections = true,
        };
        var client = new HttpClient(handler)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"minnex-node/{version}");
        return client;
    }

    /// <summary>Where a download continues: a line for each range request and the answer of the server.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>Progress of one file: the bytes on disk now, and the bytes where this run started.</summary>
    public delegate void FileProgress(PackFile file, long bytesOnDisk, long resumedAt);

    /// <summary>
    /// Makes <paramref name="target"/> the checked file, downloading what is missing. Returns false when the file was
    /// there and checked already.
    /// </summary>
    public async Task<bool> EnsureFile(PackFile file, string target, FileProgress progress, CancellationToken ct)
    {
        if (File.Exists(target))
        {
            if (new FileInfo(target).Length == file.Bytes && await Check(file, target, ct) is null) return false;
            File.Delete(target);
        }

        var part = target + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        for (var attempt = 1; ; attempt++)
        {
            string? mismatch;
            try
            {
                await DownloadWithRetries(file, part, progress, ct);
                mismatch = await Check(file, part, ct);
            }
            catch (TooLong e)
            {
                mismatch = e.Message;
            }
            if (mismatch is null)
            {
                File.Move(part, target, overwrite: true);
                return true;
            }
            File.Delete(part);
            DeleteChunkFiles(part);
            if (attempt == 2)
            {
                throw new PackException(502, "checksum_mismatch",
                    $"{file.Path} does not match its pin two times: {mismatch}. The publisher's file may have changed; the pack needs a new manifest.");
            }
        }
    }

    /// <summary>
    /// A connection that fails or breaks is tried again two times, after 2 and 6 seconds, each time from the bytes on
    /// disk. Then the install stops, and the next install continues from there.
    /// </summary>
    async Task DownloadWithRetries(PackFile file, string part, FileProgress progress, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await Download(file, part, progress, ct);
                return;
            }
            catch (PackException e) when (e.Code == "download_failed" && attempt < RetryDelays.Length + 1)
            {
                Log?.Invoke($"{e.Message} Trying again in {RetryDelays[attempt - 1].TotalSeconds:0} seconds.");
                await Task.Delay(RetryDelays[attempt - 1], ct);
            }
        }
    }

    static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(6)];

    async Task Download(PackFile file, string part, FileProgress progress, CancellationToken ct)
    {
        var have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > file.Bytes)
        {
            File.Delete(part);
            DeleteChunkFiles(part);
            have = 0;
        }
        var resumedAt = have;
        progress(file, have, resumedAt);
        var pieces = file.Parts is { Count: > 0 } parts
            ? parts.Select(p => (p.Url, p.Bytes)).ToArray()
            : [(file.Url, file.Bytes)];
        long start = 0;
        foreach (var (url, bytes) in pieces)
        {
            var end = start + bytes;
            if (have < end)
            {
                await DownloadRange(file, url, part, offsetInPiece: have - start, pieceStart: start, pieceBytes: bytes,
                    onBytes: onDisk => progress(file, onDisk, resumedAt), ct);
                have = new FileInfo(part).Length;
                if (have != end)
                {
                    throw new PackException(502, "download_failed",
                        $"{file.Path}: the server sent {have - start} of {bytes} bytes from {Host(url)}.");
                }
            }
            start = end;
        }
    }

    async Task DownloadRange(PackFile file, string url, string part, long offsetInPiece, long pieceStart, long pieceBytes,
        Action<long> onBytes, CancellationToken ct)
    {
        if (pieceBytes - offsetInPiece >= ParallelThresholdBytes)
        {
            await DownloadParallel(file, url, part, offsetInPiece, pieceStart, pieceBytes, onBytes, ct);
            return;
        }
        await DownloadSingleStream(file, url, part, offsetInPiece, pieceStart, pieceBytes, onBytes, ct);
    }

    async Task DownloadParallel(PackFile file, string url, string part, long offsetInPiece, long pieceStart, long pieceBytes,
        Action<long> onBytes, CancellationToken ct)
    {
        var remaining = pieceBytes - offsetInPiece;
        var chunkCount = ParallelConnections;
        var chunkSize = remaining / chunkCount;
        var chunks = new (long From, long ToInclusive, long Length, string Path)[chunkCount];
        var chunkHave = new long[chunkCount];
        for (var i = 0; i < chunkCount; i++)
        {
            var from = offsetInPiece + i * chunkSize;
            var toInclusive = i == chunkCount - 1 ? pieceBytes - 1 : from + chunkSize - 1;
            var length = toInclusive - from + 1;
            var chunkPath = $"{part}.c{i}";
            chunks[i] = (from, toInclusive, length, chunkPath);
            var have = File.Exists(chunkPath) ? new FileInfo(chunkPath).Length : 0;
            if (have > length)
            {
                File.Delete(chunkPath);
                have = 0;
            }
            chunkHave[i] = have;
        }

        long lastReport = 0;
        var reportGate = new object();
        void ReportProgress(int index, long onDisk)
        {
            long total;
            lock (reportGate)
            {
                chunkHave[index] = onDisk;
                total = pieceStart + offsetInPiece;
                for (var i = 0; i < chunkCount; i++) total += chunkHave[i];
                if (total - lastReport < BufferBytes * 4 && total != pieceStart + pieceBytes) return;
                lastReport = total;
            }
            onBytes(total);
        }

        // Probe chunk 0 first so servers that ignore Range fall back cleanly to single-stream without wasted connections.
        HttpResponseMessage? chunk0Response = null;
        if (chunkHave[0] < chunks[0].Length)
        {
            var c0 = chunks[0];
            var req0From = c0.From + chunkHave[0];
            using var req0 = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = http.DefaultRequestVersion,
                VersionPolicy = http.DefaultVersionPolicy,
            };
            req0.Headers.Range = new RangeHeaderValue(req0From, c0.ToInclusive);
            try
            {
                chunk0Response = await http.SendAsync(req0, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException e)
            {
                throw new PackException(502, "download_failed", $"{file.Path}: {Host(url)} cannot be reached: {e.Message}{(e.InnerException is { } inner ? $" ({inner.Message})" : "")}");
            }

            if (chunk0Response.StatusCode == HttpStatusCode.OK)
            {
                using (chunk0Response)
                {
                    Log?.Invoke($"{file.Path}: {Host(url)} ignored parallel range request (answered 200 OK); falling back to single-stream download.");
                    DeleteChunkFiles(part);
                    await StreamResponseToFileAsync(file, url, chunk0Response, part, writeAt: pieceStart, limit: pieceStart + pieceBytes, pieceBytes, onBytes, ct);
                    return;
                }
            }
            if (chunk0Response.StatusCode != HttpStatusCode.PartialContent)
            {
                var status = (int)chunk0Response.StatusCode;
                var reason = chunk0Response.ReasonPhrase;
                chunk0Response.Dispose();
                throw new PackException(502, "download_failed", $"{file.Path}: {Host(url)} answered {status} {reason}.");
            }
            var from0 = chunk0Response.Content.Headers.ContentRange?.From;
            if (from0 != req0From)
            {
                chunk0Response.Dispose();
                throw new PackException(502, "download_failed", $"{file.Path}: {Host(url)} answered the range request from byte {from0}, not {req0From}.");
            }
            Log?.Invoke($"{file.Path}: downloading {remaining} bytes from {Host(url)} using {chunkCount} parallel range requests.");
        }

        using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var serverIgnoredRange = false;
        var tasks = new List<Task>(chunkCount);

        if (chunk0Response is not null)
        {
            var resp0 = chunk0Response;
            var c0 = chunks[0];
            var start0 = chunkHave[0];
            tasks.Add(Task.Run(async () =>
            {
                using (resp0)
                {
                    await StreamResponseToFileAsync(file, url, resp0, c0.Path, writeAt: start0, limit: c0.Length, c0.Length,
                        bytes => ReportProgress(0, bytes), fallbackCts.Token);
                }
            }, fallbackCts.Token));
        }

        for (var i = 1; i < chunkCount; i++)
        {
            if (chunkHave[i] >= chunks[i].Length) continue;
            var idx = i;
            var c = chunks[idx];
            var startAt = chunkHave[idx];
            var reqFrom = c.From + startAt;
            tasks.Add(Task.Run(async () =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url)
                {
                    Version = http.DefaultRequestVersion,
                    VersionPolicy = http.DefaultVersionPolicy,
                };
                req.Headers.Range = new RangeHeaderValue(reqFrom, c.ToInclusive);
                HttpResponseMessage resp;
                try
                {
                    resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, fallbackCts.Token);
                }
                catch (HttpRequestException e)
                {
                    throw new PackException(502, "download_failed", $"{file.Path}: {Host(url)} cannot be reached: {e.Message}{(e.InnerException is { } inner ? $" ({inner.Message})" : "")}");
                }
                using (resp)
                {
                    if (resp.StatusCode == HttpStatusCode.OK)
                    {
                        Volatile.Write(ref serverIgnoredRange, true);
                        await fallbackCts.CancelAsync();
                        return;
                    }
                    if (resp.StatusCode != HttpStatusCode.PartialContent)
                    {
                        throw new PackException(502, "download_failed", $"{file.Path}: {Host(url)} answered {(int)resp.StatusCode} {resp.ReasonPhrase}.");
                    }
                    var from = resp.Content.Headers.ContentRange?.From;
                    if (from != reqFrom)
                        throw new PackException(502, "download_failed", $"{file.Path}: {Host(url)} answered the range request from byte {from}, not {reqFrom}.");
                    await StreamResponseToFileAsync(file, url, resp, c.Path, writeAt: startAt, limit: c.Length, c.Length,
                        bytes => ReportProgress(idx, bytes), fallbackCts.Token);
                }
            }, fallbackCts.Token));
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (Volatile.Read(ref serverIgnoredRange) && !ct.IsCancellationRequested)
        {
            Log?.Invoke($"{file.Path}: {Host(url)} ignored a parallel range request; falling back to single-stream download.");
            DeleteChunkFiles(part);
            await DownloadSingleStream(file, url, part, offsetInPiece, pieceStart, pieceBytes, onBytes, ct);
            return;
        }
        if (Volatile.Read(ref serverIgnoredRange))
        {
            Log?.Invoke($"{file.Path}: {Host(url)} ignored a parallel range request; falling back to single-stream download.");
            DeleteChunkFiles(part);
            await DownloadSingleStream(file, url, part, offsetInPiece, pieceStart, pieceBytes, onBytes, ct);
            return;
        }

        // Merge completed chunks in order into the .part file.
        await using (var output = new FileStream(part, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, BufferBytes, useAsync: true))
        {
            var writePos = pieceStart + offsetInPiece;
            output.SetLength(writePos);
            output.Position = writePos;
            var buffer = new byte[BufferBytes];
            for (var i = 0; i < chunkCount; i++)
            {
                var c = chunks[i];
                var chunkLen = File.Exists(c.Path) ? new FileInfo(c.Path).Length : 0;
                if (chunkLen != c.Length)
                    throw new PackException(502, "download_failed", $"{file.Path}: parallel chunk {i + 1} has {chunkLen} of {c.Length} bytes from {Host(url)}.");
                await using var chunkIn = new FileStream(c.Path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true);
                while (true)
                {
                    var read = await chunkIn.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }
            await output.FlushAsync(ct);
            onBytes(output.Position);
        }
        DeleteChunkFiles(part);
    }

    async Task DownloadSingleStream(PackFile file, string url, string part, long offsetInPiece, long pieceStart, long pieceBytes,
        Action<long> onBytes, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url)
        {
            Version = http.DefaultRequestVersion,
            VersionPolicy = http.DefaultVersionPolicy,
        };
        if (offsetInPiece > 0) request.Headers.Range = new RangeHeaderValue(offsetInPiece, null);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException e)
        {
            throw new PackException(502, "download_failed", $"{file.Path}: {Host(url)} cannot be reached: {e.Message}{(e.InnerException is { } inner ? $" ({inner.Message})" : "")}");
        }

        using (response)
        {
            long writeAt;
            if (offsetInPiece > 0)
                Log?.Invoke($"{file.Path}: asked {response.RequestMessage?.RequestUri?.Host ?? Host(url)} for the bytes from {offsetInPiece}; it answered {(int)response.StatusCode} {response.ReasonPhrase}{(response.Content.Headers.ContentRange is { } cr ? $" ({cr})" : "")}");
            if (response.StatusCode == HttpStatusCode.PartialContent && offsetInPiece > 0)
            {
                var from = response.Content.Headers.ContentRange?.From;
                if (from != offsetInPiece)
                    throw new PackException(502, "download_failed", $"{file.Path}: {Host(url)} answered the range request from byte {from}, not {offsetInPiece}.");
                writeAt = pieceStart + offsetInPiece;
            }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                writeAt = pieceStart; // the server ignored the range: start this piece again
            }
            else if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && offsetInPiece >= pieceBytes)
            {
                return;
            }
            else
            {
                throw new PackException(502, "download_failed",
                    $"{file.Path}: {Host(url)} answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            }

            await StreamResponseToFileAsync(file, url, response, part, writeAt, limit: pieceStart + pieceBytes, pieceBytes, onBytes, ct);
        }
    }

    static async Task StreamResponseToFileAsync(PackFile file, string url, HttpResponseMessage response, string destPath,
        long writeAt, long limit, long expectedBytes, Action<long> onBytes, CancellationToken ct)
    {
        await using var output = new FileStream(destPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, BufferBytes, useAsync: true);
        output.SetLength(writeAt);
        output.Position = writeAt;
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[BufferBytes];
        var lastReport = writeAt;
        // A connection that sends nothing for a minute is stalled: stop, and the next run continues from here.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (true)
        {
            stall.CancelAfter(StallTimeout);
            int read;
            try
            {
                read = await input.ReadAsync(buffer, stall.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await output.FlushAsync(CancellationToken.None);
                throw new PackException(502, "download_failed", $"{file.Path}: {Host(url)} sent nothing for {StallTimeout.TotalSeconds:0} seconds. Install again to continue.");
            }
            catch (IOException e)
            {
                await output.FlushAsync(CancellationToken.None);
                throw new PackException(502, "download_failed", $"{file.Path}: the connection to {Host(url)} broke: {e.Message} Install again to continue.");
            }
            if (read == 0) break;
            if (output.Position + read > limit)
                throw new TooLong($"{Host(url)} sent more than {expectedBytes} bytes");
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            if (output.Position - lastReport >= BufferBytes * 4 || output.Position == limit)
            {
                lastReport = output.Position;
                onBytes(output.Position);
            }
        }
        await output.FlushAsync(ct);
        onBytes(output.Position);
    }

    static void DeleteChunkFiles(string part)
    {
        for (var i = 0; i < ParallelConnections; i++)
        {
            var chunkPath = $"{part}.c{i}";
            if (File.Exists(chunkPath))
            {
                try { File.Delete(chunkPath); } catch (IOException) { }
            }
        }
    }

    /// <summary>Null when the bytes and the SHA-256 of the file and of each part match the manifest, else why not.</summary>
    public static async Task<string?> Check(PackFile file, string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(file.Sha256)) return "the manifest has no SHA-256 pin";
        var length = new FileInfo(path).Length;
        if (length != file.Bytes) return $"{length} bytes, not {file.Bytes}";
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var parts = file.Parts ?? [];
        var partIndex = 0;
        long partLeft = parts.Count > 0 ? parts[0].Bytes : 0;
        using var partHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferBytes, useAsync: true);
        var buffer = new byte[BufferBytes];
        while (true)
        {
            var read = await input.ReadAsync(buffer, ct);
            if (read == 0) break;
            whole.AppendData(buffer, 0, read);
            var offset = 0;
            while (offset < read && partIndex < parts.Count)
            {
                var take = (int)Math.Min(partLeft, read - offset);
                partHash.AppendData(buffer, offset, take);
                offset += take;
                partLeft -= take;
                if (partLeft == 0)
                {
                    var digest = Convert.ToHexStringLower(partHash.GetHashAndReset());
                    if (digest != parts[partIndex].Sha256) return $"part {partIndex + 1} has the SHA-256 {digest}, not {parts[partIndex].Sha256}";
                    partIndex++;
                    if (partIndex < parts.Count) partLeft = parts[partIndex].Bytes;
                }
            }
        }
        var sha = Convert.ToHexStringLower(whole.GetHashAndReset());
        return sha == file.Sha256 ? null : $"the SHA-256 is {sha}, not {file.Sha256}";
    }

    /// <summary>The server sent more bytes than the pin: the file does not match.</summary>
    sealed class TooLong(string message) : Exception(message);

    static string Host(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : url;
}
