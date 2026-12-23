using System.Text.Json;
using System.Text.Json.Nodes;
using NetVips;

namespace Minnex.Node.Host.Broker;

/// <summary>A decoded picture: upright, 8-bit RGB, at most the long edge that the caller asked for.</summary>
/// <param name="Scale">Pixels of the upright input image for each pixel of this picture.</param>
public sealed record DecodedImage(int Width, int Height, byte[] Rgb, int OriginalLongEdge, double Scale);

/// <summary>
/// The image inputs of the capabilities (node-api.md, Bytes). The runtime decodes no files, so Node decodes them here
/// with libvips, as Minnex Photos does.
/// </summary>
public static class ImageInputs
{
    /// <summary>The largest inline file after decoding: 4 MiB.</summary>
    public const int MaxBytes = 4 << 20;

    static readonly string[] MediaTypes = ["image/jpeg", "image/png", "image/webp", "image/tiff"];

    static ImageInputs()
    {
        // Pictures come from other programs: only the loaders that libvips calls safe for untrusted files, and no cache.
        global::NetVips.NetVips.BlockUntrusted = true;
        global::NetVips.Cache.Max = 0;
    }

    /// <summary>Checks an <c>images</c> array and returns the file of each image. Throws 400 <c>invalid_input</c>.</summary>
    public static IReadOnlyList<byte[]> Read(JsonObject? input, int max)
    {
        if (input is null) throw NodeFailure.Invalid("input is required.", "input");
        if (input["images"] is not JsonArray images || images.Count < 1 || images.Count > max)
            throw NodeFailure.Invalid($"images must be 1 to {max} files.", "input.images");
        var files = new byte[images.Count][];
        for (var index = 0; index < images.Count; index++)
        {
            var field = $"input.images[{index}]";
            if (images[index] is not JsonObject image) throw NodeFailure.Invalid("an image is { base64, mediaType }.", field);
            if (image.ContainsKey("upload"))
                throw NodeFailure.Invalid("this Node takes inline images only: { base64, mediaType }.", field);
            if (image["mediaType"]?.GetValueKind() != JsonValueKind.String || !MediaTypes.Contains((string?)image["mediaType"]))
                throw NodeFailure.Invalid($"mediaType must be one of {string.Join(", ", MediaTypes)}.", field);
            if (image["base64"]?.GetValueKind() != JsonValueKind.String) throw NodeFailure.Invalid("base64 is required.", field);
            var text = (string)image["base64"]!;
            // The length bound first, so a long string is not decoded only to be refused.
            if (text.Length / 4 * 3 > MaxBytes + 3) throw new NodeFailure(413, "too_large", $"{field} is more than 4 MiB.");
            var buffer = new byte[text.Length / 4 * 3 + 3];
            if (!Convert.TryFromBase64String(text, buffer, out var length)) throw NodeFailure.Invalid("base64 is not valid.", field);
            if (length > MaxBytes) throw new NodeFailure(413, "too_large", $"{field} is more than 4 MiB.");
            files[index] = buffer[..length];
            CheckHeader(files[index], field);
        }
        return files;
    }

    /// <summary>Decodes a file to upright RGB with a long edge of at most <paramref name="maxLongEdge"/>.</summary>
    public static DecodedImage Decode(byte[] file, int maxLongEdge)
    {
        var owned = new List<Image>();
        try
        {
            // Thumbnail applies the EXIF orientation, shrinks while it loads, and leaves a smaller picture as it is.
            var current = Own(owned, Image.ThumbnailBuffer(file, maxLongEdge, height: maxLongEdge, size: Enums.Size.Down));
            if (current.HasAlpha()) current = Own(owned, current.Flatten(background: [255.0]));
            if (current.Interpretation != Enums.Interpretation.Srgb) current = Own(owned, current.Colourspace(Enums.Interpretation.Srgb));
            if (current.Format != Enums.BandFormat.Uchar) current = Own(owned, current.Cast(Enums.BandFormat.Uchar));
            if (current.Bands == 1) current = Own(owned, current.Bandjoin(current, current));
            else if (current.Bands > 3) current = Own(owned, current.ExtractBand(0, n: 3));
            using var header = Image.NewFromBuffer(file, access: Enums.Access.Sequential);
            var originalLongEdge = Math.Max(header.Width, header.Height);
            return new DecodedImage(current.Width, current.Height, current.WriteToMemory<byte>(), originalLongEdge, originalLongEdge / (double)Math.Max(current.Width, current.Height));
        }
        catch (VipsException e)
        {
            throw NodeFailure.Invalid($"The image could not be decoded: {e.Message.Trim()}", "input.images");
        }
        finally
        {
            foreach (var image in owned) image.Dispose();
        }
    }

    static void CheckHeader(byte[] file, string field)
    {
        try
        {
            using var header = Image.NewFromBuffer(file, access: Enums.Access.Sequential);
        }
        catch (VipsException)
        {
            throw NodeFailure.Invalid("the file is not a picture that Node can read.", field);
        }
    }

    static Image Own(List<Image> owned, Image image)
    {
        owned.Add(image);
        return image;
    }
}
