namespace Minnex.Node.Runtime;

/// <summary>
/// Aligns a face to the five-point ArcFace template in a 112 px crop and measures the crop: the
/// recognition model reads the crop, and the crop's sharpness and the landmarks' yaw say how usable
/// the face is.
/// </summary>
public static class FaceAlignment
{
    public const int CropSize = 112;

    /// <summary>Left eye, right eye, nose, left and right mouth corner in the 112 px crop.</summary>
    public static readonly float[] Template =
    {
        38.2946f, 51.6963f,
        73.5318f, 51.5014f,
        56.0252f, 71.7366f,
        41.5493f, 92.3655f,
        70.7299f, 92.2041f,
    };

    /// <summary>
    /// The similarity transform (rotation, uniform scale, translation) from the five landmarks to the
    /// template, as a row-major 2 x 3 matrix from picture to crop. It is a least-median-of-squares
    /// estimate: transforms through pairs of landmarks, drawn by the fixed-seed generator and draw
    /// order OpenCV's estimateAffinePartial2D uses, are scored by the median squared error; the
    /// landmarks within 2.5 robust standard deviations of the best one are its inliers, and the
    /// transform is fitted to them by least squares. A landmark far off the template, as in a turned
    /// head, then does not pull the crop.
    /// </summary>
    public static double[] EstimateSimilarity(ReadOnlySpan<float> landmarks)
    {
        if (landmarks.Length != 10)
        {
            throw new ArgumentException("Face alignment needs five landmarks as ten values.", nameof(landmarks));
        }

        const int count = 5;
        const int modelPoints = 2;
        // The iterations for 99% confidence with 45% outliers: log(0.01) / log(1 - 0.55^2), rounded.
        const int iterations = 13;
        var generator = new OpenCvRandom();
        double[]? best = null;
        var bestMedian = double.MaxValue;
        Span<float> errors = stackalloc float[count];
        Span<float> sorted = stackalloc float[count];
        Span<int> pair = stackalloc int[modelPoints];
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            for (var i = 0; i < modelPoints; i++)
            {
                int index;
                do
                {
                    index = generator.Uniform(count);
                }
                while (pair[..i].Contains(index));
                pair[i] = index;
            }

            var model = SimilarityThroughTwo(landmarks, pair[0], pair[1]);
            if (model is null)
            {
                continue;
            }

            SquaredErrors(landmarks, model, errors);
            errors.CopyTo(sorted);
            sorted.Sort();
            var median = (double)sorted[count / 2];
            if (median < bestMedian)
            {
                bestMedian = median;
                best = model;
            }
        }

        if (best is null)
        {
            throw new ArgumentException("Face landmarks must not all be at one point.", nameof(landmarks));
        }

        var sigma = Math.Max(2.5 * 1.4826 * (1 + (5.0 / (count - modelPoints))) * Math.Sqrt(bestMedian), 0.001);
        var threshold = (float)(sigma * sigma);
        SquaredErrors(landmarks, best, errors);
        Span<bool> inliers = stackalloc bool[count];
        var inlierCount = 0;
        for (var index = 0; index < count; index++)
        {
            inliers[index] = errors[index] <= threshold;
            inlierCount += inliers[index] ? 1 : 0;
        }

        return inlierCount >= modelPoints ? LeastSquares(landmarks, inliers) ?? best : best;
    }

    /// <summary>The similarity that maps two landmarks exactly onto their template points.</summary>
    private static double[]? SimilarityThroughTwo(ReadOnlySpan<float> landmarks, int first, int second)
    {
        double x1 = landmarks[first * 2], y1 = landmarks[(first * 2) + 1];
        double x2 = landmarks[second * 2], y2 = landmarks[(second * 2) + 1];
        double u1 = Template[first * 2], v1 = Template[(first * 2) + 1];
        double u2 = Template[second * 2], v2 = Template[(second * 2) + 1];
        var squared = ((x1 - x2) * (x1 - x2)) + ((y1 - y2) * (y1 - y2));
        if (squared <= 0)
        {
            return null;
        }

        var d = 1.0 / squared;
        var a = d * (((u1 - u2) * (x1 - x2)) + ((v1 - v2) * (y1 - y2)));
        var b = d * (((v1 - v2) * (x1 - x2)) - ((u1 - u2) * (y1 - y2)));
        var tx = d * (((v1 - v2) * ((x1 * y2) - (x2 * y1))) - (((u1 * y2) - (u2 * y1)) * (y1 - y2)) - (((u1 * x2) - (u2 * x1)) * (x1 - x2)));
        var ty = d * ((-(u1 - u2) * ((x1 * y2) - (x2 * y1))) - (((v1 * x2) - (v2 * x1)) * (x1 - x2)) - (((v1 * y2) - (v2 * y1)) * (y1 - y2)));
        return new[] { a, -b, tx, b, a, ty };
    }

    private static void SquaredErrors(ReadOnlySpan<float> landmarks, double[] model, Span<float> errors)
    {
        float m0 = (float)model[0], m1 = (float)model[1], m2 = (float)model[2];
        float m3 = (float)model[3], m4 = (float)model[4], m5 = (float)model[5];
        for (var index = 0; index < errors.Length; index++)
        {
            var x = landmarks[index * 2];
            var y = landmarks[(index * 2) + 1];
            var dx = (m0 * x) + (m1 * y) + m2 - Template[index * 2];
            var dy = (m3 * x) + (m4 * y) + m5 - Template[(index * 2) + 1];
            errors[index] = (dx * dx) + (dy * dy);
        }
    }

    /// <summary>The similarity with the least squared error over the chosen landmarks.</summary>
    private static double[]? LeastSquares(ReadOnlySpan<float> landmarks, ReadOnlySpan<bool> chosen)
    {
        double sourceX = 0, sourceY = 0, targetX = 0, targetY = 0;
        var n = 0;
        for (var index = 0; index < chosen.Length; index++)
        {
            if (!chosen[index])
            {
                continue;
            }

            sourceX += landmarks[index * 2];
            sourceY += landmarks[(index * 2) + 1];
            targetX += Template[index * 2];
            targetY += Template[(index * 2) + 1];
            n++;
        }

        sourceX /= n;
        sourceY /= n;
        targetX /= n;
        targetY /= n;
        double norm = 0, dot = 0, cross = 0;
        for (var index = 0; index < chosen.Length; index++)
        {
            if (!chosen[index])
            {
                continue;
            }

            var px = landmarks[index * 2] - sourceX;
            var py = landmarks[(index * 2) + 1] - sourceY;
            var qx = Template[index * 2] - targetX;
            var qy = Template[(index * 2) + 1] - targetY;
            norm += (px * px) + (py * py);
            dot += (px * qx) + (py * qy);
            cross += (px * qy) - (py * qx);
        }

        if (norm <= 1e-12)
        {
            return null;
        }

        var a = dot / norm;
        var b = cross / norm;
        return new[]
        {
            a, -b, targetX - ((a * sourceX) - (b * sourceY)),
            b, a, targetY - ((b * sourceX) + (a * sourceY)),
        };
    }

    /// <summary>OpenCV's multiply-with-carry generator, seeded as its robust estimators seed it.</summary>
    private struct OpenCvRandom
    {
        private ulong state;

        public OpenCvRandom()
        {
            state = ulong.MaxValue;
        }

        public int Uniform(int upper)
        {
            state = ((ulong)(uint)state * 4164903690UL) + (uint)(state >> 32);
            return (int)((uint)state % (uint)upper);
        }
    }

    /// <summary>
    /// The 112 px RGB crop through the transform, sampled bilinearly with black outside the picture,
    /// in the fixed point of OpenCV's affine warp (source positions in 1/32 px, 15-bit weights), which
    /// the recognition model and the sharpness were measured with. The result is the same to the byte.
    /// </summary>
    public static byte[] Warp(FacePicture picture, ReadOnlySpan<double> transform)
    {
        ArgumentNullException.ThrowIfNull(picture);
        if (transform.Length != 6)
        {
            throw new ArgumentException("A face transform has six values.", nameof(transform));
        }

        // Invert the picture-to-crop matrix to sample the picture for each crop pixel.
        var determinant = (transform[0] * transform[4]) - (transform[1] * transform[3]);
        if (Math.Abs(determinant) < 1e-12)
        {
            throw new ArgumentException("A face transform must be invertible.", nameof(transform));
        }

        var d = 1.0 / determinant;
        var i00 = transform[4] * d;
        var i01 = -transform[1] * d;
        var i10 = -transform[3] * d;
        var i11 = transform[0] * d;
        var i02 = (-i00 * transform[2]) - (i01 * transform[5]);
        var i12 = (-i10 * transform[2]) - (i11 * transform[5]);

        const int scale = 1 << 10;
        const int roundDelta = scale / 32 / 2;
        var stepX = new int[CropSize];
        var stepY = new int[CropSize];
        for (var x = 0; x < CropSize; x++)
        {
            stepX[x] = (int)Math.Round(i00 * x * scale);
            stepY[x] = (int)Math.Round(i10 * x * scale);
        }

        var crop = new byte[CropSize * CropSize * 3];
        var rgb = picture.Rgb;
        var width = picture.Width;
        var height = picture.Height;
        for (var y = 0; y < CropSize; y++)
        {
            var rowX = (int)Math.Round(((i01 * y) + i02) * scale) + roundDelta;
            var rowY = (int)Math.Round(((i11 * y) + i12) * scale) + roundDelta;
            for (var x = 0; x < CropSize; x++)
            {
                var sx = (rowX + stepX[x]) >> 5;
                var sy = (rowY + stepY[x]) >> 5;
                var x0 = sx >> 5;
                var y0 = sy >> 5;
                var fx = sx & 31;
                var fy = sy & 31;
                var target = ((y * CropSize) + x) * 3;
                for (var band = 0; band < 3; band++)
                {
                    var sum = (Corner(rgb, width, height, x0, y0, band) * (32 - fx) * (32 - fy))
                                    + (Corner(rgb, width, height, x0 + 1, y0, band) * fx * (32 - fy))
                                    + (Corner(rgb, width, height, x0, y0 + 1, band) * (32 - fx) * fy)
                                    + (Corner(rgb, width, height, x0 + 1, y0 + 1, band) * fx * fy);
                    crop[target + band] = (byte)Math.Clamp(((sum * 32) + (1 << 14)) >> 15, 0, 255);
                }
            }
        }

        return crop;
    }

    private static int Corner(byte[] rgb, int width, int height, int x, int y, int band) =>
                    x >= 0 && y >= 0 && x < width && y < height ? rgb[(((y * width) + x) * 3) + band] : 0;

    /// <summary>
    /// The variance of the Laplacian of the crop's grey values (ITU-R BT.601 weights in the 15-bit
    /// fixed point of OpenCV's grey conversion), with the border mirrored without repeating the edge
    /// pixel. It is finite for any crop.
    /// </summary>
    public static double Sharpness(ReadOnlySpan<byte> rgbCrop, int size = CropSize)
    {
        if (rgbCrop.Length != size * size * 3)
        {
            throw new ArgumentException($"A {size} px crop has {size * size * 3} RGB bytes.", nameof(rgbCrop));
        }

        var grey = new int[size * size];
        for (var index = 0; index < grey.Length; index++)
        {
            var pixel = index * 3;
            grey[index] = ((rgbCrop[pixel] * 9798) + (rgbCrop[pixel + 1] * 19235) + (rgbCrop[pixel + 2] * 3735) + 16384) >> 15;
        }

        double sum = 0;
        double sumOfSquares = 0;
        for (var y = 0; y < size; y++)
        {
            var up = Mirror(y - 1, size) * size;
            var down = Mirror(y + 1, size) * size;
            var row = y * size;
            for (var x = 0; x < size; x++)
            {
                var value = grey[up + x] + grey[down + x] + grey[row + Mirror(x - 1, size)] + grey[row + Mirror(x + 1, size)] - (4 * grey[row + x]);
                sum += value;
                sumOfSquares += (double)value * value;
            }
        }

        var count = (double)size * size;
        var mean = sum / count;
        return Math.Max(0, (sumOfSquares / count) - (mean * mean));
    }

    /// <summary>
    /// How far the nose is from the eye midpoint horizontally, over the eye distance (at least one
    /// pixel): 0 is frontal.
    /// </summary>
    public static double Yaw(ReadOnlySpan<float> landmarks)
    {
        if (landmarks.Length != 10)
        {
            throw new ArgumentException("Yaw needs five landmarks as ten values.", nameof(landmarks));
        }

        var eyeMidX = (landmarks[0] + landmarks[2]) / 2.0;
        var eyeDistance = Math.Sqrt(Math.Pow(landmarks[2] - landmarks[0], 2) + Math.Pow(landmarks[3] - landmarks[1], 2));
        return Math.Abs(landmarks[4] - eyeMidX) / Math.Max(1.0, eyeDistance);
    }

    private static int Mirror(int index, int size)
    {
        if (size == 1)
        {
            return 0;
        }

        if (index < 0)
        {
            return -index;
        }

        return index >= size ? (2 * size) - index - 2 : index;
    }
}
