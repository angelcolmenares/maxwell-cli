using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;

namespace Maxwell.Agents.Attachments;

/// <summary>
/// Shrinks an image to at most a number of pixels before it goes to the model (agents.json
/// <c>maxImagePixels</c>) - some servers crash or slow to a crawl on big images (Loom's
/// <c>loom-serve</c> falls over above about 1.2 megapixels). Keeps the aspect ratio, never enlarges,
/// applies the EXIF orientation first (so a phone photo isn't sent sideways), and keeps the format:
/// JPEG stays JPEG, PNG/WebP/GIF stay as they are, BMP becomes PNG.
/// </summary>
public static class ImageResizer
{
    /// <summary>A shrunk image: what to send, and the dimensions before and after.</summary>
    public sealed record Resized(byte[] Data, string MediaType, int OriginalWidth, int OriginalHeight, int Width, int Height);

    /// <summary>The image shrunk to fit <paramref name="maxPixels"/>, or null when it already fits (send it as it is).</summary>
    public static Resized? FitWithin(byte[] data, long maxPixels)
    {
        var info = Image.Identify(data);
        if ((long)info.Width * info.Height <= maxPixels)
        {
            return null;
        }

        var format = info.Metadata.DecodedImageFormat;
        using var image = Image.Load(data);
        image.Mutate(context => context.AutoOrient());
        var (width, height) = TargetSize(image.Width, image.Height, maxPixels);
        image.Mutate(context => context.Resize(width, height, KnownResamplers.Lanczos3));
        image.Metadata.ExifProfile = null; // orientation is applied; the rest (camera, GPS) isn't the model's business

        var (encoder, mediaType) = format switch
        {
            JpegFormat => ((IImageEncoder)new JpegEncoder { Quality = 90 }, "image/jpeg"),
            WebpFormat => (new WebpEncoder(), "image/webp"),
            GifFormat => (new GifEncoder(), "image/gif"),
            _ => (new PngEncoder(), "image/png"),
        };

        using var output = new MemoryStream();
        image.Save(output, encoder);
        return new Resized(output.ToArray(), mediaType, info.Width, info.Height, image.Width, image.Height);
    }

    /// <summary>The largest size with the same proportions and at most <paramref name="maxPixels"/> pixels.</summary>
    internal static (int Width, int Height) TargetSize(int width, int height, long maxPixels)
    {
        var scale = Math.Sqrt((double)maxPixels / ((long)width * height));
        var newWidth = Math.Max(1, (int)Math.Floor(width * scale));
        var newHeight = Math.Max(1, (int)Math.Floor(height * scale));
        return (newWidth, newHeight);
    }
}
