using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;

namespace Minnex.Node.Host.Packs;

/// <summary>One run of tiles in a PMTiles directory. A run length of 0 points to a leaf directory.</summary>
public readonly record struct PmtilesEntry(ulong TileId, ulong Offset, uint Length, uint RunLength);

/// <summary>The fixed 127 bytes at the start of a PMTiles v3 archive.</summary>
public sealed class PmtilesHeader
{
    public const int Size = 127;

    /// <summary>The root directory lies in the first 16 KiB of an archive.</summary>
    public const int RootMaximum = 16384 - Size;

    public ulong RootOffset, RootLength, MetadataOffset, MetadataLength, LeafOffset, LeafLength, DataOffset, DataLength;
    public ulong AddressedTiles, TileEntries, TileContents;
    public byte Clustered, InternalCompression, TileCompression, TileType, MinZoom, MaxZoom, CenterZoom;
    public int MinLonE7, MinLatE7, MaxLonE7, MaxLatE7, CenterLonE7, CenterLatE7;

    public static PmtilesHeader Read(byte[] b)
    {
        if (b.Length < Size || !b.AsSpan(0, 7).SequenceEqual("PMTiles"u8)) throw new InvalidDataException("This is not a PMTiles archive.");
        if (b[7] != 3) throw new InvalidDataException($"PMTiles version {b[7]} is not known; version 3 is.");
        ulong U(int at) => BitConverter.ToUInt64(b, at);
        int I(int at) => BitConverter.ToInt32(b, at);
        return new PmtilesHeader
        {
            RootOffset = U(8), RootLength = U(16), MetadataOffset = U(24), MetadataLength = U(32), LeafOffset = U(40), LeafLength = U(48),
            DataOffset = U(56), DataLength = U(64), AddressedTiles = U(72), TileEntries = U(80), TileContents = U(88),
            Clustered = b[96], InternalCompression = b[97], TileCompression = b[98], TileType = b[99], MinZoom = b[100], MaxZoom = b[101],
            MinLonE7 = I(102), MinLatE7 = I(106), MaxLonE7 = I(110), MaxLatE7 = I(114), CenterZoom = b[118], CenterLonE7 = I(119), CenterLatE7 = I(123),
        };
    }

    public byte[] ToBytes()
    {
        var b = new byte[Size];
        "PMTiles"u8.CopyTo(b);
        b[7] = 3;
        void U(int at, ulong value) => BitConverter.TryWriteBytes(b.AsSpan(at, 8), value);
        void I(int at, int value) => BitConverter.TryWriteBytes(b.AsSpan(at, 4), value);
        U(8, RootOffset); U(16, RootLength); U(24, MetadataOffset); U(32, MetadataLength); U(40, LeafOffset); U(48, LeafLength);
        U(56, DataOffset); U(64, DataLength); U(72, AddressedTiles); U(80, TileEntries); U(88, TileContents);
        b[96] = Clustered; b[97] = InternalCompression; b[98] = TileCompression; b[99] = TileType; b[100] = MinZoom; b[101] = MaxZoom;
        I(102, MinLonE7); I(106, MinLatE7); I(110, MaxLonE7); I(114, MaxLatE7); b[118] = CenterZoom; I(119, CenterLonE7); I(123, CenterLatE7);
        return b;
    }
}

/// <summary>The tile ids and directories of PMTiles v3 (the Protomaps specification).</summary>
public static class Pmtiles
{
    const byte Gzip = 2;

    /// <summary>The id of a tile: the tiles of all lower zoom levels, then the place on a Hilbert curve.</summary>
    public static ulong TileId(int z, uint x, uint y)
    {
        ulong id = 0;
        for (var level = 0; level < z; level++) id += 1UL << (2 * level);
        ulong n = 1UL << z, d = 0, rx, ry, tx = x, ty = y;
        for (var s = n / 2; s > 0; s /= 2)
        {
            rx = (tx & s) > 0 ? 1UL : 0;
            ry = (ty & s) > 0 ? 1UL : 0;
            d += s * s * ((3 * rx) ^ ry);
            if (ry == 0)
            {
                if (rx == 1)
                {
                    tx = n - 1 - tx;
                    ty = n - 1 - ty;
                }
                (tx, ty) = (ty, tx);
            }
        }
        return id + d;
    }

    /// <summary>The tile column and row of a point at a zoom level (web Mercator).</summary>
    public static (uint X, uint Y) TileOf(double lon, double lat, int z)
    {
        var n = 1 << z;
        var radians = Math.Clamp(lat, -85.05112878, 85.05112878) * Math.PI / 180;
        var x = (lon + 180) / 360 * n;
        var y = (1 - Math.Asinh(Math.Tan(radians)) / Math.PI) / 2 * n;
        return ((uint)Math.Clamp((int)Math.Floor(x), 0, n - 1), (uint)Math.Clamp((int)Math.Floor(y), 0, n - 1));
    }

    /// <summary>The ids of the tiles in a box, as sorted ranges of ids, end excluded.</summary>
    public static List<(ulong First, ulong End)> Ranges(double west, double south, double east, double north, int maxZoom)
    {
        var ids = new List<ulong>();
        for (var z = 0; z <= maxZoom; z++)
        {
            var (x0, y0) = TileOf(west, north, z);
            var (x1, y1) = TileOf(east, south, z);
            for (var x = x0; x <= x1; x++)
            {
                for (var y = y0; y <= y1; y++) ids.Add(TileId(z, x, y));
            }
        }
        ids.Sort();
        var ranges = new List<(ulong First, ulong End)>();
        foreach (var id in ids)
        {
            if (ranges.Count > 0 && ranges[^1].End == id) ranges[^1] = (ranges[^1].First, id + 1);
            else ranges.Add((id, id + 1));
        }
        return ranges;
    }

    public static PmtilesEntry[] ReadDirectory(byte[] compressed, byte compression)
    {
        var bytes = compression switch
        {
            1 => compressed,
            Gzip => Gunzip(compressed),
            _ => throw new InvalidDataException($"This archive uses directory compression {compression}; Minnex Node reads gzip."),
        };
        var at = 0;
        ulong Next()
        {
            ulong value = 0;
            for (var shift = 0; ; shift += 7)
            {
                var b = bytes[at++];
                value |= (ulong)(b & 0x7f) << shift;
                if (b < 0x80) return value;
            }
        }
        var entries = new PmtilesEntry[(int)Next()];
        ulong id = 0;
        for (var i = 0; i < entries.Length; i++)
        {
            id += Next();
            entries[i] = entries[i] with { TileId = id };
        }
        for (var i = 0; i < entries.Length; i++) entries[i] = entries[i] with { RunLength = (uint)Next() };
        for (var i = 0; i < entries.Length; i++) entries[i] = entries[i] with { Length = (uint)Next() };
        for (var i = 0; i < entries.Length; i++)
        {
            var value = Next();
            // An offset of 0 means that the tile follows the one before it.
            entries[i] = entries[i] with { Offset = value == 0 && i > 0 ? entries[i - 1].Offset + entries[i - 1].Length : value == 0 ? 0 : value - 1 };
        }
        return entries;
    }

    public static byte[] WriteDirectory(IReadOnlyList<PmtilesEntry> entries)
    {
        using var raw = new MemoryStream();
        void Put(ulong value)
        {
            while (value >= 0x80)
            {
                raw.WriteByte((byte)(value | 0x80));
                value >>= 7;
            }
            raw.WriteByte((byte)value);
        }
        Put((ulong)entries.Count);
        ulong last = 0;
        foreach (var entry in entries)
        {
            Put(entry.TileId - last);
            last = entry.TileId;
        }
        foreach (var entry in entries) Put(entry.RunLength);
        foreach (var entry in entries) Put(entry.Length);
        for (var i = 0; i < entries.Count; i++)
            Put(i > 0 && entries[i].Offset == entries[i - 1].Offset + entries[i - 1].Length ? 0 : entries[i].Offset + 1);
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(raw.GetBuffer(), 0, (int)raw.Length);
        return packed.ToArray();
    }

    /// <summary>A root directory that fits its place, with leaf directories when it does not; offsets of leaves relative to their section.</summary>
    public static (byte[] Root, byte[] Leaves) BuildDirectories(IReadOnlyList<PmtilesEntry> entries)
    {
        var root = WriteDirectory(entries);
        if (root.Length <= PmtilesHeader.RootMaximum) return (root, []);
        for (var perLeaf = 4096; ; perLeaf = perLeaf * 3 / 2)
        {
            var pointers = new List<PmtilesEntry>();
            using var leaves = new MemoryStream();
            for (var start = 0; start < entries.Count; start += perLeaf)
            {
                var leaf = WriteDirectory(entries.Skip(start).Take(perLeaf).ToArray());
                pointers.Add(new PmtilesEntry(entries[start].TileId, (ulong)leaves.Position, (uint)leaf.Length, 0));
                leaves.Write(leaf);
            }
            root = WriteDirectory(pointers);
            if (root.Length <= PmtilesHeader.RootMaximum) return (root, leaves.ToArray());
        }
    }

    static byte[] Gunzip(byte[] compressed)
    {
        using var gzip = new GZipStream(new MemoryStream(compressed), CompressionMode.Decompress);
        using var bytes = new MemoryStream();
        gzip.CopyTo(bytes);
        return bytes.ToArray();
    }
}

/// <summary>
/// Makes a map on this computer from a publisher's PMTiles build: reads the directories with range requests, keeps the
/// tiles of a box up to a zoom level, and writes a new archive. Only those bytes come over the network. A broken run
/// continues in its <c>.part</c> file.
/// </summary>
public sealed class PmtilesExtractor(HttpClient http)
{
    /// <summary>Tiles at most this far apart are read in one request; the gap costs less than another request.</summary>
    const ulong JoinGap = 1 << 20;

    /// <summary>The largest single request.</summary>
    const ulong MostInRequest = 64 << 20;

    const int Tries = 5;

    /// <summary>A request that takes longer has stalled, for example after a network change: it is tried again.</summary>
    static readonly TimeSpan RequestTimeout = TimeSpan.FromMinutes(3);

    /// <param name="progress">Bytes of tiles written, and the bytes of tiles in all.</param>
    public async Task Extract(string url, double west, double south, double east, double north, int maxZoom, string target, Action<long, long> progress, CancellationToken ct)
    {
        // A fixed url can get a new file during a long run: every request names the file that the plan comes from.
        var (first, tag) = await RangeWithTag(url, ct);
        var header = PmtilesHeader.Read(first);
        if (header.Clustered != 1) throw new InvalidDataException("The build is not clustered, so its tiles cannot be read in order.");
        if (header.InternalCompression != 2) throw new InvalidDataException($"The build uses directory compression {header.InternalCompression}; Minnex Node reads gzip.");
        var wanted = Pmtiles.Ranges(west, south, east, north, Math.Min(maxZoom, header.MaxZoom));
        var kept = await Collect(url, tag, header, wanted, ct);
        if (kept.Count == 0) throw new InvalidDataException("The build holds no tiles in this box.");

        // Tiles keep their source order. Tiles with the same bytes share one place, as in the build.
        var places = new Dictionary<ulong, ulong>();
        var sources = new List<(ulong Offset, uint Length)>();
        var entries = new List<PmtilesEntry>(kept.Count);
        ulong written = 0, addressed = 0;
        foreach (var entry in kept)
        {
            if (!places.TryGetValue(entry.Offset, out var place))
            {
                places[entry.Offset] = place = written;
                sources.Add((entry.Offset, entry.Length));
                written += entry.Length;
            }
            addressed += entry.RunLength;
            entries.Add(entry with { Offset = place });
        }

        var (root, leaves) = Pmtiles.BuildDirectories(entries);
        var metadata = header.MetadataLength == 0 ? [] : await Range(url, tag, (long)header.MetadataOffset, (long)header.MetadataLength, ct);
        var made = new PmtilesHeader
        {
            RootOffset = PmtilesHeader.Size,
            RootLength = (ulong)root.Length,
            MetadataOffset = PmtilesHeader.Size + (ulong)root.Length,
            MetadataLength = (ulong)metadata.Length,
            LeafOffset = PmtilesHeader.Size + (ulong)root.Length + (ulong)metadata.Length,
            LeafLength = (ulong)leaves.Length,
            DataOffset = PmtilesHeader.Size + (ulong)root.Length + (ulong)metadata.Length + (ulong)leaves.Length,
            DataLength = written,
            AddressedTiles = addressed,
            TileEntries = (ulong)entries.Count,
            TileContents = (ulong)sources.Count,
            Clustered = 1,
            InternalCompression = 2,
            TileCompression = header.TileCompression,
            TileType = header.TileType,
            MinZoom = header.MinZoom,
            MaxZoom = (byte)Math.Min(maxZoom, header.MaxZoom),
            MinLonE7 = (int)(west * 1e7),
            MinLatE7 = (int)(south * 1e7),
            MaxLonE7 = (int)(east * 1e7),
            MaxLatE7 = (int)(north * 1e7),
            CenterZoom = (byte)Math.Min(maxZoom, header.MaxZoom),
            CenterLonE7 = (int)((west + east) / 2 * 1e7),
            CenterLatE7 = (int)((south + north) / 2 * 1e7),
        };

        var part = target + ".part";
        byte[] plan = [.. made.ToBytes(), .. root, .. metadata, .. leaves];
        var lead = (long)made.DataOffset;
        await using var output = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1 << 20, useAsync: true);
        // A run of the same build plans the same bytes, so what is on disk stays, up to the last whole tile. A part file
        // that another build began starts with another plan, and nothing of it stays.
        var onDisk = new byte[plan.Length];
        var same = output.Length >= lead && await output.ReadAsync(onDisk, ct) == plan.Length && onDisk.AsSpan().SequenceEqual(plan);
        long done = 0;
        if (same)
        {
            foreach (var (_, length) in sources)
            {
                if (lead + done + length > output.Length) break;
                done += length;
            }
        }
        else
        {
            output.SetLength(0);
            output.Position = 0;
            await output.WriteAsync(plan, ct);
        }
        output.SetLength(lead + done);
        output.Position = lead + done;
        progress(done, (long)written);

        foreach (var (from, end, pieces) in Requests(sources, (ulong)done))
        {
            ct.ThrowIfCancellationRequested();
            var chunk = await Range(url, tag, (long)(header.DataOffset + from), (long)(end - from), ct);
            foreach (var (offset, length) in pieces) await output.WriteAsync(chunk.AsMemory((int)(offset - from), (int)length), ct);
            done += pieces.Sum(p => (long)p.Length);
            progress(done, (long)written);
        }
        await output.DisposeAsync();
        File.Move(part, target, overwrite: true);
    }

    /// <summary>The kept runs of the build, cut to the box, in tile order. Only leaves that can hold kept tiles are read.</summary>
    async Task<List<PmtilesEntry>> Collect(string url, EntityTagHeaderValue? tag, PmtilesHeader header, List<(ulong First, ulong End)> wanted, CancellationToken ct)
    {
        var kept = new List<PmtilesEntry>();
        var root = Pmtiles.ReadDirectory(await Range(url, tag, (long)header.RootOffset, (long)header.RootLength, ct), header.InternalCompression);
        async Task Walk(PmtilesEntry[] directory, ulong end)
        {
            for (var i = 0; i < directory.Length; i++)
            {
                var entry = directory[i];
                var next = i + 1 < directory.Length ? directory[i + 1].TileId : end;
                if (entry.RunLength == 0)
                {
                    if (!Touches(wanted, entry.TileId, next)) continue;
                    var leaf = await Range(url, tag, (long)(header.LeafOffset + entry.Offset), entry.Length, ct);
                    await Walk(Pmtiles.ReadDirectory(leaf, header.InternalCompression), next);
                }
                else
                {
                    Cut(entry, wanted, kept);
                }
            }
        }
        await Walk(root, ulong.MaxValue);
        return kept;
    }

    static int FirstAfter(List<(ulong First, ulong End)> ranges, ulong id)
    {
        int low = 0, high = ranges.Count;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (ranges[middle].End <= id) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    static bool Touches(List<(ulong First, ulong End)> ranges, ulong first, ulong end)
    {
        var i = FirstAfter(ranges, first);
        return i < ranges.Count && ranges[i].First < end;
    }

    static void Cut(PmtilesEntry entry, List<(ulong First, ulong End)> ranges, List<PmtilesEntry> kept)
    {
        var end = entry.TileId + entry.RunLength;
        for (var i = FirstAfter(ranges, entry.TileId); i < ranges.Count && ranges[i].First < end; i++)
        {
            var first = Math.Max(ranges[i].First, entry.TileId);
            var last = Math.Min(ranges[i].End, end);
            kept.Add(entry with { TileId = first, RunLength = (uint)(last - first) });
        }
    }

    /// <summary>Requests in writing order, after <paramref name="skip"/> bytes that are on disk already.</summary>
    static IEnumerable<(ulong First, ulong End, List<(ulong Offset, uint Length)> Pieces)> Requests(List<(ulong Offset, uint Length)> sources, ulong skip)
    {
        var pieces = new List<(ulong Offset, uint Length)>();
        ulong first = 0, end = 0;
        foreach (var (offset, length) in sources)
        {
            if (skip >= length)
            {
                skip -= length;
                continue;
            }
            if (pieces.Count > 0 && (offset < end || offset - end > JoinGap || offset + length - first > MostInRequest))
            {
                yield return (first, end, pieces);
                pieces = [];
            }
            if (pieces.Count == 0) first = offset;
            pieces.Add((offset, length));
            end = offset + length;
        }
        if (pieces.Count > 0) yield return (first, end, pieces);
    }

    /// <summary>The header of the build, and its strong entity tag when it has one.</summary>
    async Task<(byte[] Bytes, EntityTagHeaderValue? Tag)> RangeWithTag(string url, CancellationToken ct)
    {
        EntityTagHeaderValue? tag = null;
        var bytes = await Range(url, null, 0, PmtilesHeader.Size, ct, response => tag = response.Headers.ETag is { IsWeak: false } strong ? strong : null);
        return (bytes, tag);
    }

    async Task<byte[]> Range(string url, EntityTagHeaderValue? tag, long offset, long length, CancellationToken ct, Action<HttpResponseMessage>? seen = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stall.CancelAfter(RequestTimeout);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(offset, offset + length - 1);
                if (tag is not null) request.Headers.IfMatch.Add(tag);
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token);
                if (response.StatusCode == HttpStatusCode.PreconditionFailed) throw new InvalidDataException($"{url} changed during the run. Install it again.");
                if (response.StatusCode != HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From is { } from && from != offset)
                    throw new HttpRequestException($"{url} did not answer the range request ({(int)response.StatusCode}).");
                var bytes = await response.Content.ReadAsByteArrayAsync(stall.Token);
                if (bytes.Length != length) throw new HttpRequestException($"{url} gave {bytes.Length} bytes of {length}.");
                seen?.Invoke(response);
                return bytes;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested && attempt < Tries)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt * attempt), ct);
            }
        }
    }
}
