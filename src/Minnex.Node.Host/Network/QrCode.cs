using System.Text;

namespace Minnex.Node.Host.Network;

/// <summary>
/// Minimal ISO/IEC 18004 QR Code encoder (Byte mode, Error Correction Level L, Versions 1-10)
/// for printing scannable pairing QR codes in terminals with zero external dependencies.
/// </summary>
public static class QrCode
{
    // Version table for EC Level L: (version, totalCodewords, ecPerBlock, blocks, alignmentCenters).
    static readonly (int Version, int DataCodewords, int EcPerBlock, int Blocks, int[] Alignment)[] Versions =
    [
        (1, 19, 7, 1, []),
        (2, 34, 10, 1, [6, 18]),
        (3, 55, 15, 1, [6, 22]),
        (4, 80, 20, 1, [6, 26]),
        (5, 108, 26, 1, [6, 30]),
        (6, 136, 18, 2, [6, 34]),
        (7, 156, 20, 2, [6, 22, 38]),
        (8, 194, 24, 2, [6, 24, 42]),
        (9, 232, 30, 2, [6, 26, 46]),
        (10, 274, 18, 4, [6, 28, 50]),
    ];

    // Precomputed BCH(15, 5) format strings for EC Level L (01) and masks 0..7, XORed with 0x5412.
    static readonly int[] FormatInfoLevelL = [0x77C4, 0x72F3, 0x7DAA, 0x789D, 0x662F, 0x6318, 0x6C41, 0x6976];
    // Precomputed Golay(18, 6) version info for versions 7..10.
    static readonly int[] VersionInfo7To10 = [0x07C94, 0x085BC, 0x09A99, 0x0A4D3];

    public static bool[,] Encode(string text)
    {
        if (string.IsNullOrEmpty(text)) throw new ArgumentException("QR payload must not be empty.", nameof(text));
        var payload = Encoding.UTF8.GetBytes(text);

        var selected = Versions.FirstOrDefault(v =>
        {
            var countBits = v.Version < 10 ? 8 : 16;
            var requiredBits = 4 + countBits + payload.Length * 8;
            return requiredBits <= v.DataCodewords * 8;
        });
        if (selected.Version == 0)
            throw new ArgumentException($"QR payload too long ({payload.Length} bytes, max 271 bytes).", nameof(text));

        var dataCodewords = BuildDataCodewords(payload, selected.Version, selected.DataCodewords);
        var codewords = InterleaveWithEcc(dataCodewords, selected.Blocks, selected.EcPerBlock);

        var size = selected.Version * 4 + 17;
        var modules = new bool[size, size];
        var isFunction = new bool[size, size];

        DrawFunctionPatterns(modules, isFunction, selected.Version, selected.Alignment);
        DrawCodewords(modules, isFunction, codewords);

        // Apply mask 0 ((r + c) % 2 == 0) and write format info for EC Level L + mask 0.
        for (var r = 0; r < size; r++)
        {
            for (var c = 0; c < size; c++)
            {
                if (!isFunction[r, c] && ((r + c) & 1) == 0)
                    modules[r, c] = !modules[r, c];
            }
        }
        DrawFormatBits(modules, FormatInfoLevelL[0]);
        return modules;
    }

    /// <summary>Renders a QR matrix as compact ASCII (<c>##</c> for dark, <c>  </c> for light) with a 2-module quiet zone.</summary>
    public static string RenderAscii(string text)
    {
        var matrix = Encode(text);
        var size = matrix.GetLength(0);
        const int border = 2;
        var sb = new StringBuilder();
        for (var r = -border; r < size + border; r++)
        {
            for (var c = -border; c < size + border; c++)
            {
                var dark = r >= 0 && r < size && c >= 0 && c < size && matrix[r, c];
                sb.Append(dark ? "##" : "  ");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>Renders a QR matrix as a self-contained inline SVG element with a 2-module quiet zone.</summary>
    public static string RenderSvg(string text)
    {
        var matrix = Encode(text);
        var size = matrix.GetLength(0);
        const int border = 2;
        var span = size + border * 2;
        var path = new StringBuilder(size * size * 8);
        for (var r = 0; r < size; r++)
        {
            for (var c = 0; c < size; c++)
            {
                if (!matrix[r, c]) continue;
                path.Append('M').Append(c + border).Append(' ').Append(r + border).Append("h1v1h-1z");
            }
        }
        return $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {span} {span}\" width=\"184\" height=\"184\" role=\"img\" aria-label=\"Pairing QR code\" shape-rendering=\"crispEdges\"><rect width=\"{span}\" height=\"{span}\" rx=\"1.5\" fill=\"#ffffff\"/><path fill=\"#1b1816\" d=\"{path}\"/></svg>";
    }

    static byte[] BuildDataCodewords(byte[] payload, int version, int capacity)
    {
        var bits = new List<bool>(capacity * 8);
        void AppendBits(int value, int count)
        {
            for (var i = count - 1; i >= 0; i--) bits.Add(((value >> i) & 1) != 0);
        }

        AppendBits(0b0100, 4); // Byte mode
        AppendBits(payload.Length, version < 10 ? 8 : 16);
        foreach (var b in payload) AppendBits(b, 8);

        var maxBits = capacity * 8;
        var terminator = Math.Min(4, maxBits - bits.Count);
        AppendBits(0, terminator);
        while (bits.Count % 8 != 0) bits.Add(false);

        var result = new byte[capacity];
        var byteCount = bits.Count / 8;
        for (var i = 0; i < byteCount; i++)
        {
            byte val = 0;
            for (var b = 0; b < 8; b++)
            {
                val = (byte)((val << 1) | (bits[i * 8 + b] ? 1 : 0));
            }
            result[i] = val;
        }
        byte[] pad = [0xEC, 0x11];
        for (var i = byteCount; i < capacity; i++) result[i] = pad[(i - byteCount) & 1];
        return result;
    }

    static byte[] InterleaveWithEcc(byte[] data, int numBlocks, int ecPerBlock)
    {
        var shortBlockLen = data.Length / numBlocks;
        var numLongBlocks = data.Length % numBlocks;
        var numShortBlocks = numBlocks - numLongBlocks;
        var dataBlocks = new byte[numBlocks][];
        var eccBlocks = new byte[numBlocks][];
        var gen = ReedSolomonGenerator(ecPerBlock);

        var offset = 0;
        for (var i = 0; i < numBlocks; i++)
        {
            var len = shortBlockLen + (i >= numShortBlocks ? 1 : 0);
            var block = new byte[len];
            Array.Copy(data, offset, block, 0, len);
            offset += len;
            dataBlocks[i] = block;
            eccBlocks[i] = ReedSolomonRemainder(block, gen);
        }

        var output = new List<byte>(data.Length + numBlocks * ecPerBlock);
        var maxDataLen = shortBlockLen + (numLongBlocks > 0 ? 1 : 0);
        for (var i = 0; i < maxDataLen; i++)
        {
            for (var b = 0; b < numBlocks; b++)
            {
                if (i < dataBlocks[b].Length) output.Add(dataBlocks[b][i]);
            }
        }
        for (var i = 0; i < ecPerBlock; i++)
        {
            for (var b = 0; b < numBlocks; b++) output.Add(eccBlocks[b][i]);
        }
        return output.ToArray();
    }

    static byte[] ReedSolomonGenerator(int degree)
    {
        var result = new byte[degree];
        result[degree - 1] = 1;
        byte root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                result[j] = GfMul(result[j], root);
                if (j + 1 < degree) result[j] ^= result[j + 1];
            }
            root = GfMul(root, 0x02);
        }
        return result;
    }

    static byte[] ReedSolomonRemainder(byte[] data, byte[] generator)
    {
        var result = new byte[generator.Length];
        foreach (var b in data)
        {
            var factor = (byte)(b ^ result[0]);
            Array.Copy(result, 1, result, 0, result.Length - 1);
            result[^1] = 0;
            for (var i = 0; i < generator.Length; i++)
                result[i] ^= GfMul(generator[i], factor);
        }
        return result;
    }

    static byte GfMul(byte x, byte y)
    {
        int z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >> 7) * 0x11D);
            z ^= ((y >> i) & 1) * x;
        }
        return (byte)z;
    }

    static void DrawFunctionPatterns(bool[,] modules, bool[,] isFunction, int version, int[] alignment)
    {
        var size = modules.GetLength(0);
        void Set(int r, int c, bool dark)
        {
            modules[r, c] = dark;
            isFunction[r, c] = true;
        }

        // Timing patterns.
        for (var i = 0; i < size; i++)
        {
            Set(6, i, (i & 1) == 0);
            Set(i, 6, (i & 1) == 0);
        }

        // Three finder patterns with separators.
        void Finder(int top, int left)
        {
            for (var dr = -1; dr <= 7; dr++)
            {
                for (var dc = -1; dc <= 7; dc++)
                {
                    var r = top + dr;
                    var c = left + dc;
                    if (r < 0 || r >= size || c < 0 || c >= size) continue;
                    var dist = Math.Max(Math.Abs(dr - 3), Math.Abs(dc - 3));
                    Set(r, c, dist != 2 && dist != 4);
                }
            }
        }
        Finder(0, 0);
        Finder(0, size - 7);
        Finder(size - 7, 0);

        // Alignment patterns.
        for (var i = 0; i < alignment.Length; i++)
        {
            for (var j = 0; j < alignment.Length; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == alignment.Length - 1) || (i == alignment.Length - 1 && j == 0))
                    continue;
                var cr = alignment[i];
                var cc = alignment[j];
                for (var dr = -2; dr <= 2; dr++)
                {
                    for (var dc = -2; dc <= 2; dc++)
                        Set(cr + dr, cc + dc, Math.Max(Math.Abs(dr), Math.Abs(dc)) != 1);
                }
            }
        }

        // Reserve format info areas and dark module.
        for (var i = 0; i <= 5; i++) Set(8, i, false);
        Set(8, 7, false);
        Set(8, 8, false);
        Set(7, 8, false);
        for (var i = 9; i < 15; i++) Set(14 - i, 8, false);
        for (var i = 0; i < 8; i++) Set(8, size - 1 - i, false);
        for (var i = 8; i < 15; i++) Set(size - 15 + i, 8, false);
        Set(size - 8, 8, true);

        // Version info blocks for versions >= 7.
        if (version >= 7)
        {
            var bits = VersionInfo7To10[version - 7];
            for (var i = 0; i < 18; i++)
            {
                var dark = ((bits >> i) & 1) != 0;
                var a = size - 11 + i % 3;
                var b = i / 3;
                Set(a, b, dark);
                Set(b, a, dark);
            }
        }
    }

    static void DrawFormatBits(bool[,] modules, int bits)
    {
        var size = modules.GetLength(0);
        bool Bit(int i) => ((bits >> i) & 1) != 0;
        for (var i = 0; i <= 5; i++) modules[8, i] = Bit(i);
        modules[8, 7] = Bit(6);
        modules[8, 8] = Bit(7);
        modules[7, 8] = Bit(8);
        for (var i = 9; i < 15; i++) modules[14 - i, 8] = Bit(i);
        for (var i = 0; i < 8; i++) modules[8, size - 1 - i] = Bit(i);
        for (var i = 8; i < 15; i++) modules[size - 15 + i, 8] = Bit(i);
    }

    static void DrawCodewords(bool[,] modules, bool[,] isFunction, byte[] codewords)
    {
        var size = modules.GetLength(0);
        var bitIndex = 0;
        var totalBits = codewords.Length * 8;
        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            var upward = ((right + 1) & 2) == 0;
            for (var vert = 0; vert < size; vert++)
            {
                var row = upward ? size - 1 - vert : vert;
                for (var j = 0; j < 2; j++)
                {
                    var col = right - j;
                    if (isFunction[row, col]) continue;
                    var dark = bitIndex < totalBits && ((codewords[bitIndex >> 3] >> (7 - (bitIndex & 7))) & 1) != 0;
                    modules[row, col] = dark;
                    bitIndex++;
                }
            }
        }
    }
}
