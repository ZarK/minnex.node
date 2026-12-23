namespace Minnex.Node.Runtime;

/// <summary>
/// The head pose of a face from its landmarks, as MediaPipe's geometry pipeline computes it: the
/// landmarks on the near plane of a perspective camera with a vertical field of view of 63 degrees,
/// the canonical face fitted to them twice to find the scale that unprojects them, and the weighted
/// orthogonal Procrustes fit of the canonical face to the unprojected landmarks (a 3 x 3 SVD with the
/// reflection removed) as the pose.
/// </summary>
public static class FaceGeometry
{
    public const double VerticalFieldOfView = 63.0;
    public const double NearPlane = 1.0;

    /// <summary>
    /// The 3 x 3 rotation-and-scale part of the pose transform, row-major, from the first
    /// <see cref="CanonicalFace.Count"/> landmarks as fractions of a picture of the given size (z scaled
    /// like x); null when the fit is degenerate.
    /// </summary>
    internal static double[]? Pose(ReadOnlySpan<double> x, ReadOnlySpan<double> y, ReadOnlySpan<double> z, int width, int height, CanonicalFace canonical)
    {
        ArgumentNullException.ThrowIfNull(canonical);
        var count = canonical.Count;
        if (x.Length < count || y.Length < count || z.Length < count || width <= 0 || height <= 0)
        {
            throw new ArgumentException("The pose needs a landmark for every vertex of the canonical face and a picture size.");
        }

        var heightAtNear = 2 * NearPlane * Math.Tan(0.5 * VerticalFieldOfView * Math.PI / 180);
        var widthAtNear = width * heightAtNear / height;
        var left = -0.5 * widthAtNear;
        var bottom = -0.5 * heightAtNear;

        // The landmarks on the near plane, y up, z scaled as x.
        var screenX = new double[count];
        var screenY = new double[count];
        var screenZ = new double[count];
        for (var index = 0; index < count; index++)
        {
            screenX[index] = (x[index] * widthAtNear) + left;
            screenY[index] = ((1 - y[index]) * heightAtNear) + bottom;
            screenZ[index] = z[index] * widthAtNear;
        }

        var depth = screenZ.Average();

        // First scale: the screen landmarks with z turned to the right-handed system.
        var first = Fit(canonical, screenX, screenY, screenZ.Select(value => -value).ToArray());
        if (first is null)
        {
            return null;
        }

        var firstScale = ColumnNorm(first);
        var (ix, iy, iz) = Unproject(screenX, screenY, screenZ, depth, firstScale);
        var second = Fit(canonical, ix, iy, iz);
        if (second is null)
        {
            return null;
        }

        var (mx, my, mz) = Unproject(screenX, screenY, screenZ, depth, firstScale * ColumnNorm(second));
        return Fit(canonical, mx, my, mz);
    }

    /// <summary>The head's turn and tilt in degrees from the pose's rotation: turn about the vertical axis, tilt about the horizontal.</summary>
    public static (double Turn, double Tilt) HeadAngles(ReadOnlySpan<double> pose)
    {
        var turn = Math.Atan2(-pose[6], Math.Sqrt((pose[7] * pose[7]) + (pose[8] * pose[8]))) * 180 / Math.PI;
        var tilt = Math.Atan2(pose[7], pose[8]) * 180 / Math.PI;
        return (turn, tilt);
    }

    /// <summary>The landmarks unprojected with a scale: z moved to the near plane and divided by the scale, x and y by depth, z to the right-handed system.</summary>
    private static (double[] X, double[] Y, double[] Z) Unproject(double[] screenX, double[] screenY, double[] screenZ, double depth, double scale)
    {
        var count = screenX.Length;
        var x = new double[count];
        var y = new double[count];
        var z = new double[count];
        for (var index = 0; index < count; index++)
        {
            var distance = (screenZ[index] - depth + NearPlane) / scale;
            x[index] = screenX[index] * distance / NearPlane;
            y[index] = screenY[index] * distance / NearPlane;
            z[index] = -distance;
        }

        return (x, y, z);
    }

    private static double ColumnNorm(double[] matrix) =>
            Math.Sqrt((matrix[0] * matrix[0]) + (matrix[3] * matrix[3]) + (matrix[6] * matrix[6]));

    /// <summary>
    /// The weighted orthogonal Procrustes fit of the canonical face to the target points: the rotation
    /// times scale (row-major 3 x 3) that, with a translation, carries the canonical face onto the
    /// target with the least weighted squared error. The translation is not needed here and is not
    /// computed. Null when the points give no rotation or scale.
    /// </summary>
    private static double[]? Fit(CanonicalFace canonical, double[] x, double[] y, double[] z)
    {
        var count = canonical.Count;
        var total = 0.0;
        var centre = new double[3];
        for (var index = 0; index < count; index++)
        {
            var weight = canonical.Weights[index];
            total += weight;
            centre[0] += canonical.X[index] * weight;
            centre[1] += canonical.Y[index] * weight;
            centre[2] += canonical.Z[index] * weight;
        }

        if (total <= 1e-9)
        {
            return null;
        }

        centre[0] /= total;
        centre[1] /= total;
        centre[2] /= total;

        // design = sum over points of w * target * (source - centre)^T, and the scale's denominator.
        var design = new double[9];
        var denominator = 0.0;
        Span<double> source = stackalloc double[3];
        Span<double> target = stackalloc double[3];
        for (var index = 0; index < count; index++)
        {
            var weight = canonical.Weights[index];
            if (weight == 0)
            {
                continue;
            }

            source[0] = canonical.X[index] - centre[0];
            source[1] = canonical.Y[index] - centre[1];
            source[2] = canonical.Z[index] - centre[2];
            target[0] = x[index];
            target[1] = y[index];
            target[2] = z[index];
            for (var row = 0; row < 3; row++)
            {
                for (var column = 0; column < 3; column++)
                {
                    design[(row * 3) + column] += weight * target[row] * source[column];
                }
            }

            denominator += weight * ((source[0] * canonical.X[index]) + (source[1] * canonical.Y[index]) + (source[2] * canonical.Z[index]));
        }

        if (Math.Sqrt(design.Sum(value => value * value)) <= 1e-9 || denominator <= 1e-9)
        {
            return null;
        }

        var rotation = NearestRotation(design);

        // scale = trace(R^T design) / denominator: how far the fitted face stretches the canonical one.
        var numerator = 0.0;
        for (var index = 0; index < 9; index++)
        {
            numerator += rotation[index] * design[index];
        }

        var scale = numerator / denominator;
        return scale > 1e-9 ? rotation.Select(value => value * scale).ToArray() : null;
    }

    /// <summary>
    /// The rotation nearest to a 3 x 3 matrix: U V^T from its singular value decomposition, with the
    /// sign of the least singular direction turned when U V^T would be a reflection.
    /// </summary>
    internal static double[] NearestRotation(double[] matrix)
    {
        var (u, _, v) = Svd3(matrix);
        var sign = Determinant(u) * Determinant(v) < 0 ? -1.0 : 1.0;
        var rotation = new double[9];
        for (var row = 0; row < 3; row++)
        {
            for (var column = 0; column < 3; column++)
            {
                rotation[(row * 3) + column] = (u[row * 3] * v[column * 3]) + (u[(row * 3) + 1] * v[(column * 3) + 1]) + (sign * u[(row * 3) + 2] * v[(column * 3) + 2]);
            }
        }

        return rotation;
    }

    /// <summary>
    /// The singular value decomposition of a 3 x 3 matrix by one-sided Jacobi rotations: U and V
    /// (row-major, columns the singular vectors) and the singular values, largest first.
    /// </summary>
    internal static (double[] U, double[] Singular, double[] V) Svd3(double[] matrix)
    {
        var a = (double[])matrix.Clone();
        var v = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 };
        for (var sweep = 0; sweep < 60; sweep++)
        {
            var rotated = false;
            foreach (var (p, q) in new[] { (0, 1), (0, 2), (1, 2) })
            {
                double alpha = 0, beta = 0, gamma = 0;
                for (var row = 0; row < 3; row++)
                {
                    alpha += a[(row * 3) + p] * a[(row * 3) + p];
                    beta += a[(row * 3) + q] * a[(row * 3) + q];
                    gamma += a[(row * 3) + p] * a[(row * 3) + q];
                }

                if (Math.Abs(gamma) <= 1e-15 * Math.Sqrt(alpha * beta) || gamma == 0)
                {
                    continue;
                }

                rotated = true;
                var zeta = (beta - alpha) / (2 * gamma);
                var t = Math.Sign(zeta) / (Math.Abs(zeta) + Math.Sqrt(1 + (zeta * zeta)));
                if (zeta == 0)
                {
                    t = 1;
                }

                var c = 1 / Math.Sqrt(1 + (t * t));
                var s = c * t;
                for (var row = 0; row < 3; row++)
                {
                    var ap = a[(row * 3) + p];
                    var aq = a[(row * 3) + q];
                    a[(row * 3) + p] = (c * ap) - (s * aq);
                    a[(row * 3) + q] = (s * ap) + (c * aq);
                    var vp = v[(row * 3) + p];
                    var vq = v[(row * 3) + q];
                    v[(row * 3) + p] = (c * vp) - (s * vq);
                    v[(row * 3) + q] = (s * vp) + (c * vq);
                }
            }

            if (!rotated)
            {
                break;
            }
        }

        var norms = new double[3];
        for (var column = 0; column < 3; column++)
        {
            norms[column] = Math.Sqrt((a[column] * a[column]) + (a[3 + column] * a[3 + column]) + (a[6 + column] * a[6 + column]));
        }

        var order = Enumerable.Range(0, 3).OrderByDescending(column => norms[column]).ToArray();
        var u = new double[9];
        var sortedV = new double[9];
        var singular = new double[3];
        for (var rank = 0; rank < 3; rank++)
        {
            var column = order[rank];
            singular[rank] = norms[column];
            for (var row = 0; row < 3; row++)
            {
                sortedV[(row * 3) + rank] = v[(row * 3) + column];
                u[(row * 3) + rank] = norms[column] > 1e-300 ? a[(row * 3) + column] / norms[column] : 0;
            }
        }

        // A vanishing last singular value leaves its left vector free: complete U to an orthonormal basis.
        if (singular[2] <= 1e-12 * Math.Max(singular[0], 1e-300))
        {
            u[2] = (u[3] * u[7]) - (u[6] * u[4]);
            u[5] = (u[6] * u[1]) - (u[0] * u[7]);
            u[8] = (u[0] * u[4]) - (u[3] * u[1]);
        }

        return (u, singular, sortedV);
    }

    private static double Determinant(double[] m) =>
            (m[0] * ((m[4] * m[8]) - (m[5] * m[7]))) - (m[1] * ((m[3] * m[8]) - (m[5] * m[6]))) + (m[2] * ((m[3] * m[7]) - (m[4] * m[6])));
}
