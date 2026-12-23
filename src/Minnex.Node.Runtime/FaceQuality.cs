namespace Minnex.Node.Runtime;

/// <summary>
/// Which faces are good enough to start an unknown group: large enough, clearly a face, near
/// frontal and not blurred. The pixel threshold was measured on 1280 px detection pictures and is
/// scaled to the picture the face was found on; the sharpness floor is the library's 25th percentile
/// from the reference statistics, never a stored rank.
/// </summary>
public static class FaceQuality
{
    public const int GoodMinimumPixels = 48;
    public const double GoodMinimumScore = 0.85;
    public const double GoodMaximumYaw = 0.35;
    public const double SharpnessFloorPercentile = 25;

    /// <param name="pixelScale">The face picture's <see cref="FacePictureFaces.PixelScale"/>.</param>
    /// <param name="sharpnessFloor">The 25th percentile of face sharpness from the current reference statistics.</param>
    public static bool IsGood(DetectedFace face, double pixelScale, double sharpnessFloor)
    {
        ArgumentNullException.ThrowIfNull(face);
        return face.Px >= GoodMinimumPixels * pixelScale
                        && face.Score >= GoodMinimumScore
                        && face.Yaw <= GoodMaximumYaw
                        && face.Sharpness >= sharpnessFloor;
    }

    /// <summary>
    /// The sharpness floor of a set of faces: the 25th percentile of their sharpness, interpolated
    /// linearly between the nearest ranks. Null without faces.
    /// </summary>
    public static double? SharpnessFloor(IEnumerable<int> sharpness)
    {
        ArgumentNullException.ThrowIfNull(sharpness);
        var sorted = sharpness.ToArray();
        if (sorted.Length == 0)
        {
            return null;
        }

        Array.Sort(sorted);
        var rank = SharpnessFloorPercentile / 100 * (sorted.Length - 1);
        var lower = (int)Math.Floor(rank);
        var upper = Math.Min(lower + 1, sorted.Length - 1);
        return sorted[lower] + ((sorted[upper] - sorted[lower]) * (rank - lower));
    }
}
