namespace Minnex.Node.Runtime;

/// <summary>A rotated rectangle as OpenCV holds one: its centre, its size and its angle in degrees, all in single precision.</summary>
internal readonly record struct RotatedRectangle(float CenterX, float CenterY, float Width, float Height, float Angle);

/// <summary>
/// OpenCV's convex hull, minimum-area rectangle, rectangle corners, contour area and arc length, in
/// OpenCV's own single-precision arithmetic and order of operations, so text boxes and the cut-outs of
/// their lines land on the same fractions of a pixel as in the reference pipeline. The hull is
/// Sklansky's scan over the points sorted by x then y (cv::convexHull, counter-clockwise, returning
/// points); the rectangle comes from rotating calipers over the hull (cv::minAreaRect, angle in
/// [-90, 0)); the corners are cv::boxPoints'.
/// </summary>
internal static class OpenCvRectangles
{
    /// <summary>cv::minAreaRect of integer points.</summary>
    public static RotatedRectangle MinAreaRect(IReadOnlyList<(int X, int Y)> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        var asSingles = new (float X, float Y)[points.Count];
        for (var index = 0; index < asSingles.Length; index++)
        {
            asSingles[index] = (points[index].X, points[index].Y);
        }

        return MinAreaRect(asSingles, floatingPoint: false);
    }

    /// <summary>cv::minAreaRect of single-precision points.</summary>
    public static RotatedRectangle MinAreaRect(IReadOnlyList<(float X, float Y)> points)
    {
        ArgumentNullException.ThrowIfNull(points);
        return MinAreaRect(points, floatingPoint: true);
    }

    /// <summary>
    /// The indices of the points on the convex hull, in cv::convexHull's order. Integer points are
    /// given as singles with <paramref name="floatingPoint"/> false: their differences and turns are exact.
    /// </summary>
    public static int[] ConvexHull(IReadOnlyList<(float X, float Y)> points, bool floatingPoint)
    {
        ArgumentNullException.ThrowIfNull(points);
        var total = points.Count;
        if (total == 0)
        {
            return Array.Empty<int>();
        }

        var order = new int[total];
        for (var index = 0; index < total; index++)
        {
            order[index] = index;
        }

        Array.Sort(order, (a, b) =>
        {
            var (pa, pb) = (points[a], points[b]);
            if (pa.X != pb.X)
            {
                return pa.X < pb.X ? -1 : 1;
            }

            if (pa.Y != pb.Y)
            {
                return pa.Y < pb.Y ? -1 : 1;
            }

            return a.CompareTo(b);
        });
        var sorted = new (float X, float Y)[total];
        for (var index = 0; index < total; index++)
        {
            sorted[index] = points[order[index]];
        }

        int minY = 0, maxY = 0;
        for (var index = 1; index < total; index++)
        {
            var y = sorted[index].Y;
            if (sorted[minY].Y > y)
            {
                minY = index;
            }

            if (sorted[maxY].Y < y)
            {
                maxY = index;
            }
        }

        if (sorted[0].X == sorted[total - 1].X && sorted[0].Y == sorted[total - 1].Y)
        {
            return new[] { 0 };
        }

        var hull = new List<int>(total);

        // The upper half, from the left and from the right to the highest y, then the lower half.
        var upperFromRight = new int[total + 3];
        var upperFromRightCount = Sklansky(sorted, total - 1, maxY, upperFromRight, -1, -1, floatingPoint);
        var upperFromLeft = new int[total + 3];
        var upperFromLeftCount = Sklansky(sorted, 0, maxY, upperFromLeft, -1, 1, floatingPoint);
        for (var index = 0; index < upperFromRightCount - 1; index++)
        {
            hull.Add(upperFromRight[index]);
        }

        for (var index = upperFromLeftCount - 1; index > 0; index--)
        {
            hull.Add(upperFromLeft[index]);
        }

        var stop = upperFromLeftCount > 2 ? upperFromLeft[1] : upperFromRightCount > 2 ? upperFromRight[upperFromRightCount - 2] : -1;
        var lowerFromLeft = new int[total + 3];
        var lowerFromLeftCount = Sklansky(sorted, 0, minY, lowerFromLeft, 1, -1, floatingPoint);
        var lowerFromRight = new int[total + 3];
        var lowerFromRightCount = Sklansky(sorted, total - 1, minY, lowerFromRight, 1, 1, floatingPoint);
        if (stop >= 0)
        {
            var check = lowerFromLeftCount > 2 ? lowerFromLeft[1] : lowerFromLeftCount + lowerFromRightCount > 2 ? lowerFromRight[2 - lowerFromLeftCount] : -1;
            if (check == stop || (check >= 0 && sorted[check].X == sorted[stop].X && sorted[check].Y == sorted[stop].Y))
            {
                // All the points lie on one line: the lower half mirrors the upper.
                lowerFromLeftCount = Math.Min(lowerFromLeftCount, 2);
                lowerFromRightCount = Math.Min(lowerFromRightCount, 2);
            }
        }

        for (var index = 0; index < lowerFromLeftCount - 1; index++)
        {
            hull.Add(lowerFromLeft[index]);
        }

        for (var index = lowerFromRightCount - 1; index > 0; index--)
        {
            hull.Add(lowerFromRight[index]);
        }

        var indices = hull.Select(position => order[position]).ToArray();
        return CyclicallyOrdered(indices);
    }

    /// <summary>cv::boxPoints: the corners of a rotated rectangle.</summary>
    public static (float X, float Y)[] BoxPoints(RotatedRectangle rectangle)
    {
        var radians = rectangle.Angle * Math.PI / 180.0;
        var b = (float)Math.Cos(radians) * 0.5f;
        var a = (float)Math.Sin(radians) * 0.5f;
        var first = (X: rectangle.CenterX - (a * rectangle.Height) - (b * rectangle.Width), Y: rectangle.CenterY + (b * rectangle.Height) - (a * rectangle.Width));
        var second = (X: rectangle.CenterX + (a * rectangle.Height) - (b * rectangle.Width), Y: rectangle.CenterY - (b * rectangle.Height) - (a * rectangle.Width));
        return new[]
        {
            first,
            second,
            ((2 * rectangle.CenterX) - first.X, (2 * rectangle.CenterY) - first.Y),
            ((2 * rectangle.CenterX) - second.X, (2 * rectangle.CenterY) - second.Y),
        };
    }

    /// <summary>cv::contourArea: the area of a polygon, by the shoelace formula in double precision.</summary>
    public static double ContourArea(IReadOnlyList<(float X, float Y)> polygon)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        if (polygon.Count == 0)
        {
            return 0;
        }

        var area = 0.0;
        var previous = polygon[^1];
        foreach (var point in polygon)
        {
            area += ((double)previous.X * point.Y) - ((double)previous.Y * point.X);
            previous = point;
        }

        return Math.Abs(area * 0.5);
    }

    /// <summary>cv::arcLength of a closed polygon: each side's length in single precision, summed in double.</summary>
    public static double ArcLength(IReadOnlyList<(float X, float Y)> polygon)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        if (polygon.Count <= 1)
        {
            return 0;
        }

        var perimeter = 0.0;
        var previous = polygon[^1];
        foreach (var point in polygon)
        {
            var dx = point.X - previous.X;
            var dy = point.Y - previous.Y;
            perimeter += MathF.Sqrt((dx * dx) + (dy * dy));
            previous = point;
        }

        return perimeter;
    }

    private static RotatedRectangle MinAreaRect(IReadOnlyList<(float X, float Y)> points, bool floatingPoint)
    {
        var hull = ConvexHull(points, floatingPoint).Select(index => points[index]).ToArray();
        var angle = -Math.PI / 2;
        float centerX = 0, centerY = 0, width = 0, height = 0;
        if (hull.Length > 2)
        {
            var (corner, first, second) = RotatingCalipers(hull);
            centerX = corner.X + ((first.X + second.X) * 0.5f);
            centerY = corner.Y + ((first.Y + second.Y) * 0.5f);
            width = (float)Math.Sqrt(((double)second.X * second.X) + ((double)second.Y * second.Y));
            height = (float)Math.Sqrt(((double)first.X * first.X) + ((double)first.Y * first.Y));
            if (first.X == 0f && first.Y > 0f)
            {
                (width, height) = (height, width);
            }
            else
            {
                angle = -Math.Atan2(first.X, first.Y);
            }
        }
        else if (hull.Length == 2)
        {
            centerX = (hull[0].X + hull[1].X) * 0.5f;
            centerY = (hull[0].Y + hull[1].Y) * 0.5f;
            double dx = hull[0].X - hull[1].X;
            double dy = hull[0].Y - hull[1].Y;
            height = (float)Math.Sqrt((dx * dx) + (dy * dy));
            if (dx == 0)
            {
                (width, height) = (height, width);
            }
            else if (dy < 0)
            {
                angle = Math.Atan2(dy, dx);
                (width, height) = (height, width);
            }
            else if (dy > 0)
            {
                angle = -Math.Atan2(dx, dy);
            }
        }
        else if (hull.Length == 1)
        {
            (centerX, centerY) = hull[0];
        }

        return new RotatedRectangle(centerX, centerY, width, height, (float)(angle * 180 / Math.PI));
    }

    /// <summary>
    /// The rectangle of least area around a convex polygon by rotating calipers: its corner at the
    /// left and bottom calipers, and its two sides from that corner.
    /// </summary>
    private static ((float X, float Y) Corner, (float X, float Y) First, (float X, float Y) Second) RotatingCalipers((float X, float Y)[] points)
    {
        var n = points.Length;
        var edges = new (float X, float Y)[n];
        var inverseLengths = new float[n];
        int left = 0, bottom = 0, right = 0, top = 0;
        var previous = points[0];
        float leftX = previous.X, rightX = previous.X, topY = previous.Y, bottomY = previous.Y;
        for (var index = 0; index < n; index++)
        {
            if (previous.X < leftX)
            {
                (leftX, left) = (previous.X, index);
            }

            if (previous.X > rightX)
            {
                (rightX, right) = (previous.X, index);
            }

            if (previous.Y > topY)
            {
                (topY, top) = (previous.Y, index);
            }

            if (previous.Y < bottomY)
            {
                (bottomY, bottom) = (previous.Y, index);
            }

            var point = points[index + 1 < n ? index + 1 : 0];
            double dx = point.X - previous.X;
            double dy = point.Y - previous.Y;
            edges[index] = ((float)dx, (float)dy);
            inverseLengths[index] = (float)(1.0 / Math.Sqrt((dx * dx) + (dy * dy)));
            previous = point;
        }

        // The calipers start level, at the bottom, right, top and left points of the hull.
        float baseA = 1f, baseB = 0f;
        var calipers = new[] { bottom, right, top, left };
        var minimumArea = float.MaxValue;
        (int Left, float A, float Width, float B, float Height, int Bottom) best = default;
        for (var step = 0; step < n; step++)
        {
            // Each caliper's next hull edge, turned as the caliper is; the calipers turn by the smallest angle.
            var main = 0;
            var mainEdge = edges[calipers[0]];
            var rightEdge = (X: edges[calipers[1]].Y, Y: -edges[calipers[1]].X);
            if (IsClockwiseOf(rightEdge, mainEdge))
            {
                (main, mainEdge) = (1, rightEdge);
            }

            var topEdge = (X: -edges[calipers[2]].X, Y: -edges[calipers[2]].Y);
            if (IsClockwiseOf(topEdge, mainEdge))
            {
                (main, mainEdge) = (2, topEdge);
            }

            var leftEdge = (X: -edges[calipers[3]].Y, Y: edges[calipers[3]].X);
            if (IsClockwiseOf(leftEdge, mainEdge))
            {
                main = 3;
            }

            var edge = calipers[main];
            var leadX = edges[edge].X * inverseLengths[edge];
            var leadY = edges[edge].Y * inverseLengths[edge];
            (baseA, baseB) = main switch
            {
                0 => (leadX, leadY),
                1 => (leadY, -leadX),
                2 => (-leadX, -leadY),
                _ => (-leadY, leadX),
            };
            calipers[main] = calipers[main] + 1 == n ? 0 : calipers[main] + 1;

            var acrossX = points[calipers[1]].X - points[calipers[3]].X;
            var acrossY = points[calipers[1]].Y - points[calipers[3]].Y;
            var width = (acrossX * baseA) + (acrossY * baseB);
            var upX = points[calipers[2]].X - points[calipers[0]].X;
            var upY = points[calipers[2]].Y - points[calipers[0]].Y;
            var height = (-upX * baseB) + (upY * baseA);
            var area = width * height;
            if (area <= minimumArea)
            {
                minimumArea = area;
                best = (calipers[3], baseA, width, baseB, height, calipers[0]);
            }
        }

        var a1 = best.A;
        var b1 = best.B;
        var a2 = -best.B;
        var b2 = best.A;
        var c1 = (a1 * points[best.Left].X) + (points[best.Left].Y * b1);
        var c2 = (a2 * points[best.Bottom].X) + (points[best.Bottom].Y * b2);
        var inverseDeterminant = 1f / ((a1 * b2) - (a2 * b1));
        var cornerX = ((c1 * b2) - (c2 * b1)) * inverseDeterminant;
        var cornerY = ((a1 * c2) - (a2 * c1)) * inverseDeterminant;
        return ((cornerX, cornerY), (a1 * best.Width, b1 * best.Width), (a2 * best.Height, b2 * best.Height));
    }

    /// <summary>Whether the first vector, turned a quarter clockwise, points away from the second.</summary>
    private static bool IsClockwiseOf((float X, float Y) first, (float X, float Y) second)
    {
        var turnedX = first.Y;
        var turnedY = -first.X;
        return (turnedX * second.X) + (turnedY * second.Y) < 0;
    }

    /// <summary>
    /// Sklansky's scan from <paramref name="start"/> towards <paramref name="end"/> over points sorted
    /// by x then y: the positions of the hull's chain in <paramref name="stack"/>, and their count.
    /// </summary>
    private static int Sklansky((float X, float Y)[] points, int start, int end, int[] stack, int nsign, int sign2, bool floatingPoint)
    {
        var increment = end > start ? 1 : -1;
        int previous = start, current = previous + increment, next = current + increment;
        var size = 3;
        if (start == end || (points[start].X == points[end].X && points[start].Y == points[end].Y))
        {
            stack[0] = start;
            return 1;
        }

        stack[0] = previous;
        stack[1] = current;
        stack[2] = next;
        end += increment;
        while (next != end)
        {
            var currentY = points[current].Y;
            var by = points[next].Y - currentY;
            if (Math.Sign(by) != nsign)
            {
                var ax = points[current].X - points[previous].X;
                var ay = currentY - points[previous].Y;
                var bx = points[next].X - points[current].X;
                if (floatingPoint)
                {
                    (ax, ay) = Normalize(ax, ay);
                    (bx, by) = Normalize(bx, by);
                }

                var convexity = ((double)ay * bx) - ((double)ax * by);
                if (Math.Sign(convexity) == sign2 && (ax != 0 || ay != 0))
                {
                    previous = current;
                    current = next;
                    next += increment;
                    stack[size] = next;
                    size++;
                }
                else if (previous == start)
                {
                    current = next;
                    stack[1] = current;
                    next += increment;
                    stack[2] = next;
                }
                else
                {
                    stack[size - 2] = next;
                    current = previous;
                    previous = stack[size - 4];
                    size--;
                }
            }
            else
            {
                next += increment;
                stack[size - 1] = next;
            }
        }

        return size - 1;
    }

    /// <summary>cv::normalize of a two-element single-precision vector: its norm in double, each element scaled in double.</summary>
    private static (float X, float Y) Normalize(float x, float y)
    {
        var norm = Math.Sqrt(((double)x * x) + ((double)y * y));
        var scale = norm != 0 ? 1.0 / norm : 0.0;
        return ((float)(x * scale), (float)(y * scale));
    }

    /// <summary>
    /// The hull's point indices shifted cyclically so they ascend or descend from the first, when they
    /// can: the order cv::convexHull gives.
    /// </summary>
    private static int[] CyclicallyOrdered(int[] hull)
    {
        var count = hull.Length;
        if (count < 3)
        {
            return hull;
        }

        int minimum = 0, maximum = 0, ascents = 0, index;
        for (index = 1; index < count; index++)
        {
            var value = hull[index];
            ascents += hull[index - 1] < value ? 1 : 0;
            if (ascents > 1 && ascents <= index - 2)
            {
                break;
            }

            if (value < hull[minimum])
            {
                minimum = index;
            }

            if (value > hull[maximum])
            {
                maximum = index;
            }
        }

        var distance = Math.Abs(maximum - minimum);
        if ((distance == 1 || distance == count - 1) && (ascents <= 1 || ascents >= count - 2))
        {
            var ascending = (maximum + 1) % count == minimum;
            var first = ascending ? minimum : maximum;
            if (first > 0)
            {
                var shifted = new int[count];
                var position = first;
                for (index = 0; index < count; index++)
                {
                    var current = shifted[index] = hull[position];
                    var nextPosition = position + 1 < count ? position + 1 : 0;
                    if (index < count - 1 && ascending != (current < hull[nextPosition]))
                    {
                        break;
                    }

                    position = nextPosition;
                }

                if (index == count)
                {
                    return shifted;
                }
            }
        }

        return hull;
    }
}
