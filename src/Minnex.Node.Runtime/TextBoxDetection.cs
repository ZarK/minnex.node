namespace Minnex.Node.Runtime;

/// <summary>A point in pixels of a picture.</summary>
public readonly record struct TextPoint(double X, double Y);

/// <summary>
/// A detected text line: the four corners of its box in pixels of the picture, in the order top
/// left, top right, bottom right, bottom left, and the mean text probability inside the box.
/// </summary>
public sealed record TextBox(TextPoint TopLeft, TextPoint TopRight, TextPoint BottomRight, TextPoint BottomLeft, double Score)
{
    public TextPoint this[int corner] => corner switch
    {
        0 => TopLeft,
        1 => TopRight,
        2 => BottomRight,
        3 => BottomLeft,
        _ => throw new ArgumentOutOfRangeException(nameof(corner)),
    };
}

/// <summary>
/// The thresholds of text detection: a pixel is text when its probability is above
/// <see cref="Threshold"/>; a region is kept when its mean probability reaches
/// <see cref="BoxThreshold"/>; its box then grows by area x <see cref="UnclipRatio"/> / perimeter
/// on every side. At most <see cref="MaxCandidates"/> regions are read per picture.
/// </summary>
public sealed record TextDetectionSettings(
        double Threshold = 0.3,
        double BoxThreshold = 0.6,
        double UnclipRatio = 1.5,
        int MaxCandidates = 3000)
{
    /// <summary>A region whose rectangle is thinner than this is no text line.</summary>
    public const double MinimumSide = 3;

    /// <summary>A grown box thinner than this is dropped.</summary>
    public const double MinimumGrownSide = MinimumSide + 2;
}

/// <summary>
/// Text boxes from the probability map of a text detector with a differentiable-binarization head:
/// the map is thresholded, its 8-connected regions are labelled, and each region becomes the
/// minimum-area rectangle of its points (<see cref="OpenCvRectangles"/>, as the reference computes
/// it). A rectangle is scored by the mean probability inside it, grown by its unclip distance (the
/// rectangle of the truncated corners, grown on every side, which is the minimum-area rectangle of the
/// rounded offset polygon), boxed again and scaled to the picture. Boxes are then put in reading
/// order: top to bottom, and left to right within 10 pixels of height.
/// </summary>
public static class TextBoxDetection
{
    /// <summary>Boxes whose top-left corners are closer in height than this read left to right.</summary>
    public const int SameLineTolerance = 10;

    /// <summary>
    /// The boxes of one probability map of <paramref name="mapWidth"/> x <paramref name="mapHeight"/>
    /// values, in pixels of a picture of <paramref name="pictureWidth"/> x
    /// <paramref name="pictureHeight"/>, in the order the regions were found.
    /// </summary>
    public static List<TextBox> FindBoxes(ReadOnlySpan<float> probabilities, int mapWidth, int mapHeight, int pictureWidth, int pictureHeight, TextDetectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (probabilities.Length < mapWidth * mapHeight)
        {
            throw new ArgumentException($"The map holds {probabilities.Length} values, not {mapWidth} x {mapHeight}.", nameof(probabilities));
        }

        var threshold = (float)settings.Threshold;
        var regions = LabelRegions(probabilities, mapWidth, mapHeight, threshold, settings.MaxCandidates);
        var scaleX = (float)(pictureWidth / (double)mapWidth);
        var scaleY = (float)(pictureHeight / (double)mapHeight);
        var boxes = new List<TextBox>();
        foreach (var region in regions)
        {
            var (corners, shortSide) = Box(OpenCvRectangles.MinAreaRect(region));
            if (shortSide < TextDetectionSettings.MinimumSide)
            {
                continue;
            }

            var score = MeanInside(probabilities, mapWidth, mapHeight, corners);
            if (score < settings.BoxThreshold)
            {
                continue;
            }

            var (grown, grownShortSide) = Box(OpenCvRectangles.MinAreaRect(Unclip(corners, settings.UnclipRatio)));
            if (grownShortSide < TextDetectionSettings.MinimumGrownSide)
            {
                continue;
            }

            var scaled = new TextPoint[4];
            for (var corner = 0; corner < 4; corner++)
            {
                scaled[corner] = new TextPoint(
                        Math.Clamp(Math.Round((float)grown[corner].X * scaleX, MidpointRounding.ToEven), 0, pictureWidth),
                        Math.Clamp(Math.Round((float)grown[corner].Y * scaleY, MidpointRounding.ToEven), 0, pictureHeight));
            }

            boxes.Add(new TextBox(scaled[0], scaled[1], scaled[2], scaled[3], score));
        }

        return boxes;
    }

    /// <summary>
    /// Puts boxes in reading order: by the height, then the left, of their top-left corners; then a box
    /// whose top-left corner is less than <see cref="SameLineTolerance"/> pixels from the one before it
    /// in height, and left of it, moves before it.
    /// </summary>
    public static List<TextBox> ReadingOrder(IReadOnlyList<TextBox> boxes)
    {
        ArgumentNullException.ThrowIfNull(boxes);
        var sorted = boxes
                .Select((box, index) => (Box: box, Index: index))
                .OrderBy(entry => entry.Box.TopLeft.Y)
                .ThenBy(entry => entry.Box.TopLeft.X)
                .ThenBy(entry => entry.Index)
                .Select(entry => entry.Box)
                .ToList();
        for (var i = 0; i < sorted.Count - 1; i++)
        {
            for (var j = i; j >= 0; j--)
            {
                if (Math.Abs(sorted[j + 1].TopLeft.Y - sorted[j].TopLeft.Y) < SameLineTolerance && sorted[j + 1].TopLeft.X < sorted[j].TopLeft.X)
                {
                    (sorted[j], sorted[j + 1]) = (sorted[j + 1], sorted[j]);
                }
                else
                {
                    break;
                }
            }
        }

        return sorted;
    }

    /// <summary>
    /// The corners of a rectangle ordered top left, top right, bottom right, bottom left: the two with
    /// the smallest x are the left pair, and of each pair the one with the smaller y is the top.
    /// </summary>
    public static TextPoint[] OrderCorners(IReadOnlyList<TextPoint> corners)
    {
        var byX = corners.Select((point, index) => (Point: point, Index: index)).OrderBy(entry => entry.Point.X).ThenBy(entry => entry.Index).Select(entry => entry.Point).ToArray();
        var (topLeft, bottomLeft) = byX[1].Y > byX[0].Y ? (byX[0], byX[1]) : (byX[1], byX[0]);
        var (topRight, bottomRight) = byX[3].Y > byX[2].Y ? (byX[2], byX[3]) : (byX[3], byX[2]);
        return new[] { topLeft, topRight, bottomRight, bottomLeft };
    }

    /// <summary>
    /// The 8-connected regions of the values above <paramref name="threshold"/>, as the pixel
    /// coordinates of the two ends of each of their runs, in the order their first runs appear.
    /// </summary>
    internal static List<List<(int X, int Y)>> LabelRegions(ReadOnlySpan<float> map, int width, int height, float threshold, int maxRegions)
    {
        // Runs of text pixels, row after row, joined into regions with a union-find over run indices.
        var runStart = new List<int>();
        var runEnd = new List<int>();
        var runRow = new List<int>();
        var parent = new List<int>();
        var previousFirst = 0;
        var previousCount = 0;
        for (var y = 0; y < height; y++)
        {
            var row = map.Slice(y * width, width);
            var first = runStart.Count;
            var x = 0;
            while (x < width)
            {
                if (!(row[x] > threshold))
                {
                    x++;
                    continue;
                }

                var start = x;
                while (x < width && row[x] > threshold)
                {
                    x++;
                }

                var run = runStart.Count;
                runStart.Add(start);
                runEnd.Add(x - 1);
                runRow.Add(y);
                parent.Add(run);

                // 8-connected: a run touches each run of the row above that overlaps it widened by one.
                for (var above = previousFirst; above < previousFirst + previousCount; above++)
                {
                    if (runEnd[above] < start - 1)
                    {
                        continue;
                    }

                    if (runStart[above] > x)
                    {
                        break;
                    }

                    Union(parent, above, run);
                }
            }

            previousFirst = first;
            previousCount = runStart.Count - first;
        }

        var regionOf = new Dictionary<int, int>();
        var regions = new List<List<(int X, int Y)>>();
        for (var run = 0; run < runStart.Count; run++)
        {
            var root = Find(parent, run);
            if (!regionOf.TryGetValue(root, out var region))
            {
                if (regions.Count >= maxRegions)
                {
                    continue;
                }

                region = regions.Count;
                regionOf[root] = region;
                regions.Add(new List<(int X, int Y)>());
            }

            regions[region].Add((runStart[run], runRow[run]));
            if (runEnd[run] != runStart[run])
            {
                regions[region].Add((runEnd[run], runRow[run]));
            }
        }

        return regions;
    }

    /// <summary>
    /// A rectangle as the reference boxes it: its corners rounded to 1/1024 pixel in single precision
    /// and put in the order top left, top right, bottom right, bottom left, and its shorter side rounded
    /// alike, so rounding noise never moves a box across a whole pixel where it is truncated later.
    /// </summary>
    internal static (TextPoint[] Corners, double ShortSide) Box(RotatedRectangle rectangle)
    {
        var corners = OpenCvRectangles.BoxPoints(rectangle).Select(point => new TextPoint(SnapToSingle(point.X), SnapToSingle(point.Y))).ToArray();
        return (OrderCorners(corners), Snap(Math.Min(rectangle.Width, rectangle.Height)));
    }

    /// <summary>A coordinate rounded to 1/1024 pixel.</summary>
    internal static double Snap(double value) => Math.Round(value * 1024) / 1024;

    /// <summary>
    /// The corners of a box grown by its unclip distance, area x ratio / perimeter, on every side: the
    /// minimum-area rectangle of its corners truncated to whole pixels, that much wider and taller.
    /// </summary>
    internal static (float X, float Y)[] Unclip(IReadOnlyList<TextPoint> corners, double ratio)
    {
        var box = corners.Select(point => (X: (float)point.X, Y: (float)point.Y)).ToArray();
        var perimeter = OpenCvRectangles.ArcLength(box);
        var distance = perimeter > 0 ? OpenCvRectangles.ContourArea(box) * ratio / perimeter : 0;
        var truncated = box.Select(point => (MathF.Truncate(point.X), MathF.Truncate(point.Y))).ToArray();
        var rectangle = OpenCvRectangles.MinAreaRect(truncated);
        var grown = rectangle with { Width = (float)(rectangle.Width + (2 * distance)), Height = (float)(rectangle.Height + (2 * distance)) };
        return OpenCvRectangles.BoxPoints(grown).Select(point => (SnapToSingle(point.X), SnapToSingle(point.Y))).ToArray();
    }

    /// <summary>
    /// The mean of the map's values over the quadrilateral <paramref name="corners"/> (in map pixels)
    /// as the reference measures it: over the pixels that bound the corners, with the corners truncated
    /// to whole pixels and the quadrilateral filled as OpenCV fills a polygon (<see cref="PolygonMask"/>).
    /// </summary>
    internal static double MeanInside(ReadOnlySpan<float> map, int width, int height, IReadOnlyList<TextPoint> corners)
    {
        var xmin = Math.Clamp((int)Math.Floor(corners.Min(point => point.X)), 0, width - 1);
        var xmax = Math.Clamp((int)Math.Ceiling(corners.Max(point => point.X)), 0, width - 1);
        var ymin = Math.Clamp((int)Math.Floor(corners.Min(point => point.Y)), 0, height - 1);
        var ymax = Math.Clamp((int)Math.Ceiling(corners.Max(point => point.Y)), 0, height - 1);
        var maskWidth = xmax - xmin + 1;
        var maskHeight = ymax - ymin + 1;
        var polygon = corners.Select(point => ((int)(point.X - xmin), (int)(point.Y - ymin))).ToArray();
        var mask = PolygonMask.Fill(polygon, maskWidth, maskHeight);
        var sum = 0.0;
        var count = 0L;
        for (var y = 0; y < maskHeight; y++)
        {
            var row = map.Slice(((ymin + y) * width) + xmin, maskWidth);
            for (var x = 0; x < maskWidth; x++)
            {
                if (mask[(y * maskWidth) + x])
                {
                    sum += row[x];
                    count++;
                }
            }
        }

        return count == 0 ? 0 : sum / count;
    }

    private static float SnapToSingle(float value) => (float)Snap(value);

    private static int Find(List<int> parent, int node)
    {
        while (parent[node] != node)
        {
            parent[node] = parent[parent[node]];
            node = parent[node];
        }

        return node;
    }

    private static void Union(List<int> parent, int a, int b)
    {
        var rootA = Find(parent, a);
        var rootB = Find(parent, b);
        if (rootA != rootB)
        {
            // The older run's root stays the root, so a region keeps the order of its first run.
            if (rootA < rootB)
            {
                parent[rootB] = rootA;
            }
            else
            {
                parent[rootA] = rootB;
            }
        }
    }
}

/// <summary>
/// A polygon with whole-pixel corners filled the way OpenCV fills one: every edge drawn as an
/// 8-connected line (clipped to the picture), then on each row from the top corner to the row above
/// the bottom corner the pixels whose centres lie between the edges, the edges followed in 16.16 fixed
/// point from their clipped ends.
/// </summary>
internal static class PolygonMask
{
    private const int Shift = 16;
    private const long One = 1L << Shift;

    public static bool[] Fill(IReadOnlyList<(int X, int Y)> polygon, int width, int height)
    {
        var mask = new bool[width * height];
        var edges = new List<(int Top, int Bottom, long X, long Step)>(polygon.Count);
        for (var index = 0; index < polygon.Count; index++)
        {
            var (ax, ay) = polygon[(index + polygon.Count - 1) % polygon.Count];
            var (bx, by) = polygon[index];
            DrawLine(mask, width, height, ax, ay, bx, by);
            long fromX = (long)ax << Shift, fromY = ay, toX = (long)bx << Shift, toY = by;
            if (!Inside(ax, ay, width, height) || !Inside(bx, by, width, height))
            {
                var (_, cx0, cy0, cx1, cy1) = ClipLine(width, height, ax, ay, bx, by);
                if (cy0 != cy1)
                {
                    (fromX, fromY, toX, toY) = ((long)cx0 << Shift, cy0, (long)cx1 << Shift, cy1);
                }
            }

            if (ay == by)
            {
                continue;
            }

            var step = (toX - fromX) / (toY - fromY);
            edges.Add(ay < by ? (ay, by, fromX + ((ay - fromY) * step), step) : (by, ay, toX + ((by - toY) * step), step));
        }

        if (edges.Count < 2)
        {
            return mask;
        }

        var top = edges.Min(edge => edge.Top);
        var bottom = Math.Min(edges.Max(edge => edge.Bottom), height);
        var xs = new List<long>(4);
        for (var y = Math.Max(0, top); y < bottom; y++)
        {
            xs.Clear();
            foreach (var edge in edges)
            {
                if (edge.Top <= y && y < edge.Bottom)
                {
                    xs.Add(edge.X + ((y - edge.Top) * edge.Step));
                }
            }

            xs.Sort();
            for (var pair = 0; pair + 1 < xs.Count; pair += 2)
            {
                var from = (int)((xs[pair] + One - 1) >> Shift);
                var to = (int)(xs[pair + 1] >> Shift);
                if (from < width && to >= 0)
                {
                    for (var x = Math.Max(0, from); x <= Math.Min(width - 1, to); x++)
                    {
                        mask[(y * width) + x] = true;
                    }
                }
            }
        }

        return mask;
    }

    /// <summary>An 8-connected line from left to right, as OpenCV draws one, clipped to the mask.</summary>
    private static void DrawLine(bool[] mask, int width, int height, int x0, int y0, int x1, int y1)
    {
        if (!Inside(x0, y0, width, height) || !Inside(x1, y1, width, height))
        {
            bool visible;
            (visible, x0, y0, x1, y1) = ClipLine(width, height, x0, y0, x1, y1);
            if (!visible)
            {
                return;
            }
        }

        if (x1 < x0)
        {
            (x0, y0, x1, y1) = (x1, y1, x0, y0);
        }

        var dx = x1 - x0;
        var dy = y1 - y0;
        var stepY = dy < 0 ? -1 : 1;
        dy = Math.Abs(dy);
        var steep = dy > dx;
        if (steep)
        {
            (dx, dy) = (dy, dx);
        }

        var error = dx - (dy + dy);
        var x = x0;
        var y = y0;
        for (var count = 0; count <= dx; count++)
        {
            if ((uint)x < (uint)width && (uint)y < (uint)height)
            {
                mask[(y * width) + x] = true;
            }

            var minor = error < 0;
            error += -(dy + dy) + (minor ? dx + dx : 0);
            if (steep)
            {
                y += stepY;
                x += minor ? 1 : 0;
            }
            else
            {
                x++;
                y += minor ? stepY : 0;
            }
        }
    }

    /// <summary>The part of a line inside the mask, as OpenCV clips one; false when no part is inside.</summary>
    private static (bool Visible, int X0, int Y0, int X1, int Y1) ClipLine(int width, int height, long x1, long y1, long x2, long y2)
    {
        long right = width - 1;
        long bottom = height - 1;
        var c1 = Code(x1, y1, right, bottom);
        var c2 = Code(x2, y2, right, bottom);
        if ((c1 & c2) == 0 && (c1 | c2) != 0)
        {
            long a;
            if ((c1 & 12) != 0)
            {
                a = c1 < 8 ? 0 : bottom;
                x1 += (long)((double)(a - y1) * (x2 - x1) / (y2 - y1));
                y1 = a;
                c1 = (x1 < 0 ? 1 : 0) + (x1 > right ? 2 : 0);
            }

            if ((c2 & 12) != 0)
            {
                a = c2 < 8 ? 0 : bottom;
                x2 += (long)((double)(a - y2) * (x2 - x1) / (y2 - y1));
                y2 = a;
                c2 = (x2 < 0 ? 1 : 0) + (x2 > right ? 2 : 0);
            }

            if ((c1 & c2) == 0 && (c1 | c2) != 0)
            {
                if (c1 != 0)
                {
                    a = c1 == 1 ? 0 : right;
                    y1 += (long)((double)(a - x1) * (y2 - y1) / (x2 - x1));
                    x1 = a;
                    c1 = 0;
                }

                if (c2 != 0)
                {
                    a = c2 == 1 ? 0 : right;
                    y2 += (long)((double)(a - x2) * (y2 - y1) / (x2 - x1));
                    x2 = a;
                    c2 = 0;
                }
            }
        }

        return ((c1 | c2) == 0, (int)x1, (int)y1, (int)x2, (int)y2);
    }

    private static int Code(long x, long y, long right, long bottom) =>
            (x < 0 ? 1 : 0) + (x > right ? 2 : 0) + (y < 0 ? 4 : 0) + (y > bottom ? 8 : 0);

    private static bool Inside(int x, int y, int width, int height) => (uint)x < (uint)width && (uint)y < (uint)height;
}
