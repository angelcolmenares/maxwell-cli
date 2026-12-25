using SkiaSharp;

namespace Maxwell.Agents.Attachments;

/// <summary>
/// Shrinks an image to at most a number of pixels before it goes to the model (agents.json
/// <c>maxImagePixels</c>) - some servers crash or slow to a crawl on big images (Loom's
/// <c>loom-serve</c> falls over above about 1.2 megapixels). Keeps the aspect ratio, never enlarges,
/// applies the EXIF orientation (so a phone photo isn't sent sideways) and drops the rest of the
/// metadata. JPEG stays JPEG (quality 90), PNG and WebP stay as they are; GIF and BMP become PNG.
/// Only PNG, JPEG, GIF, WebP and BMP are decoded - anything else (a renamed file in another format)
/// is refused rather than handed to a decoder Maxwell doesn't need.
/// </summary>
public static class ImageResizer
{
    /// <summary>A shrunk image: what to send, and the dimensions before and after (as displayed).</summary>
    public sealed record Resized(byte[] Data, string MediaType, int OriginalWidth, int OriginalHeight, int Width, int Height);

    private static readonly HashSet<SKEncodedImageFormat> Decodable =
        [SKEncodedImageFormat.Png, SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Gif, SKEncodedImageFormat.Webp, SKEncodedImageFormat.Bmp];

    /// <summary>The image shrunk to fit <paramref name="maxPixels"/>, or null when it already fits (send it as it is).</summary>
    /// <exception cref="NotSupportedException">Not a PNG, JPEG, GIF, WebP or BMP image Maxwell can read.</exception>
    public static Resized? FitWithin(byte[] data, long maxPixels)
    {
        using var skData = SKData.CreateCopy(data);
        using var codec = SKCodec.Create(skData) ?? throw new NotSupportedException("not an image Maxwell can read");
        if (!Decodable.Contains(codec.EncodedFormat))
        {
            throw new NotSupportedException($"{codec.EncodedFormat} images aren't supported (PNG, JPEG, GIF, WebP or BMP)");
        }

        var (storedWidth, storedHeight) = (codec.Info.Width, codec.Info.Height);
        if ((long)storedWidth * storedHeight <= maxPixels)
        {
            return null;
        }

        var origin = codec.EncodedOrigin;
        var swaps = SwapsSides(origin);
        var (originalWidth, originalHeight) = swaps ? (storedHeight, storedWidth) : (storedWidth, storedHeight);

        using var decoded = SKBitmap.Decode(codec) ?? throw new NotSupportedException("the image couldn't be decoded");
        var (width, height) = TargetSize(storedWidth, storedHeight, maxPixels);
        using var scaled = decoded.Resize(new SKImageInfo(width, height, decoded.ColorType, decoded.AlphaType, decoded.ColorSpace), new SKSamplingOptions(SKCubicResampler.Mitchell))
                           ?? throw new NotSupportedException("the image couldn't be resized");
        using var upright = Orient(scaled, origin);

        var (format, quality, mediaType) = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Jpeg => (SKEncodedImageFormat.Jpeg, 90, "image/jpeg"),
            SKEncodedImageFormat.Webp => (SKEncodedImageFormat.Webp, 90, "image/webp"),
            _ => (SKEncodedImageFormat.Png, 100, "image/png"),
        };

        using var image = SKImage.FromBitmap(upright);
        using var encoded = image.Encode(format, quality) ?? throw new NotSupportedException($"the image couldn't be encoded as {format}");
        return new Resized(encoded.ToArray(), mediaType, originalWidth, originalHeight, upright.Width, upright.Height);
    }

    /// <summary>The largest size with the same proportions and at most <paramref name="maxPixels"/> pixels.</summary>
    internal static (int Width, int Height) TargetSize(int width, int height, long maxPixels)
    {
        var scale = Math.Sqrt((double)maxPixels / ((long)width * height));
        var newWidth = Math.Max(1, (int)Math.Floor(width * scale));
        var newHeight = Math.Max(1, (int)Math.Floor(height * scale));
        return (newWidth, newHeight);
    }

    private static bool SwapsSides(SKEncodedOrigin origin) =>
        origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    /// <summary>
    /// The bitmap as it should be displayed, per its EXIF orientation. Each matrix maps a stored pixel
    /// (x, y) of a w x h bitmap to where it's displayed: x' = ScaleX·x + SkewX·y + TransX, y' = SkewY·x + ScaleY·y + TransY.
    /// </summary>
    private static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        float w = source.Width, h = source.Height;
        SKMatrix? matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1), // mirrored
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1), // upside down
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1), // mirrored upside down
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1), // transposed
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1), // rotate 90° clockwise
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1), // transverse
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1), // rotate 90° counter-clockwise
            _ => null,
        };

        if (matrix is not { } transform)
        {
            return source.Copy();
        }

        var swaps = SwapsSides(origin);
        var result = new SKBitmap(new SKImageInfo(swaps ? source.Height : source.Width, swaps ? source.Width : source.Height, source.ColorType, source.AlphaType, source.ColorSpace));
        using var canvas = new SKCanvas(result);
        canvas.SetMatrix(transform);
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest)); // whole-pixel moves: nothing to interpolate
        return result;
    }
}
