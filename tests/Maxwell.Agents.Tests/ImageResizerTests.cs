using Maxwell.Agents.Attachments;
using SkiaSharp;

namespace Maxwell.Agents.Tests;

/// <summary>agents.json "maxImagePixels": big @images shrunk before they reach a model that can't take them.</summary>
public sealed class ImageResizerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-resize-").FullName;

    // Four quadrants - red, green / blue, white - so every orientation looks different.
    private static readonly SKColor[] Quadrants = [SKColors.Red, SKColors.Lime, SKColors.Blue, SKColors.White];

    private static byte[] Encode(int width, int height, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        {
            for (var i = 0; i < 4; i++)
            {
                using var paint = new SKPaint { Color = Quadrants[i] };
                canvas.DrawRect(i % 2 * width / 2f, i / 2 * height / 2f, width / 2f, height / 2f, paint);
            }
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 100);
        return data.ToArray();
    }

    /// <summary>A JPEG with an EXIF Orientation tag, as cameras and phones write it (SkiaSharp's encoder writes none).</summary>
    private static byte[] Jpeg(int width, int height, ushort orientation = 1)
    {
        var jpeg = Encode(width, height, SKEncodedImageFormat.Jpeg);
        byte[] tiff = [(byte)'M', (byte)'M', 0, 42, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0, 0, 0, 0, 0];
        byte[] exif = [.. "Exif"u8, 0, 0, .. tiff];
        var length = exif.Length + 2;
        return [jpeg[0], jpeg[1], 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. exif, .. jpeg[2..]];
    }

    private static SKSizeI SizeOf(byte[] data)
    {
        using var codec = SKCodec.Create(SKData.CreateCopy(data));
        return new SKSizeI(codec.Info.Width, codec.Info.Height);
    }

    [Theory]
    [InlineData(1400, 900, 1_000_000, 1247, 801)] // the screenshot that crashes loom-serve
    [InlineData(4032, 3024, 1_000_000, 1154, 866)] // a phone photo
    [InlineData(3000, 10, 1000, 547, 1)] // never below 1 pixel
    public void Keeps_the_proportions_within_the_limit(int width, int height, long max, int expectedWidth, int expectedHeight)
    {
        var (w, h) = ImageResizer.TargetSize(width, height, max);
        Assert.Equal((expectedWidth, expectedHeight), (w, h));
        Assert.True((long)w * h <= max);
    }

    [Fact]
    public void An_image_that_fits_is_sent_as_it_is() => Assert.Null(ImageResizer.FitWithin(Jpeg(1000, 1000), 1_000_000));

    [Fact]
    public void A_big_jpeg_stays_a_jpeg_at_the_new_size()
    {
        var resized = ImageResizer.FitWithin(Jpeg(1400, 900), 1_000_000)!;

        Assert.Equal(("image/jpeg", 1400, 900, 1247, 801), (resized.MediaType, resized.OriginalWidth, resized.OriginalHeight, resized.Width, resized.Height));
        Assert.Equal(new SKSizeI(1247, 801), SizeOf(resized.Data));
        using var codec = SKCodec.Create(SKData.CreateCopy(resized.Data));
        Assert.Equal(SKEncodedImageFormat.Jpeg, codec.EncodedFormat);
    }

    // Displayed corners (top-left, top-right, bottom-left, bottom-right) as indexes into Quadrants.
    [Theory]
    [InlineData(1, 0, 1, 2, 3)]
    [InlineData(2, 1, 0, 3, 2)] // mirrored
    [InlineData(3, 3, 2, 1, 0)] // upside down
    [InlineData(4, 2, 3, 0, 1)] // mirrored upside down
    [InlineData(5, 0, 2, 1, 3)] // transposed
    [InlineData(6, 2, 0, 3, 1)] // rotated 90° clockwise - the usual phone portrait
    [InlineData(7, 3, 1, 2, 0)] // transverse
    [InlineData(8, 1, 3, 0, 2)] // rotated 90° counter-clockwise
    public void A_phone_photo_is_turned_upright(ushort orientation, int topLeft, int topRight, int bottomLeft, int bottomRight)
    {
        var resized = ImageResizer.FitWithin(Jpeg(400, 200, orientation), 20_000)!;

        var turned = orientation >= 5;
        Assert.Equal(turned ? (200, 400) : (400, 200), (resized.OriginalWidth, resized.OriginalHeight));
        Assert.Equal(turned ? (100, 200) : (200, 100), (resized.Width, resized.Height));

        using var bitmap = SKBitmap.Decode(resized.Data); // no EXIF left: decoded as is
        Assert.Equal((resized.Width, resized.Height), (bitmap.Width, bitmap.Height));
        int Corner(float x, float y) => Nearest(bitmap.GetPixel((int)(x * bitmap.Width), (int)(y * bitmap.Height)));
        Assert.Equal((topLeft, topRight, bottomLeft, bottomRight), (Corner(0.25f, 0.25f), Corner(0.75f, 0.25f), Corner(0.25f, 0.75f), Corner(0.75f, 0.75f)));
    }

    private static int Nearest(SKColor color) => Enumerable.Range(0, 4).MinBy(i =>
        Math.Abs(Quadrants[i].Red - color.Red) + Math.Abs(Quadrants[i].Green - color.Green) + Math.Abs(Quadrants[i].Blue - color.Blue));

    [Theory]
    [InlineData(SKEncodedImageFormat.Png, "image/png")]
    [InlineData(SKEncodedImageFormat.Webp, "image/webp")]
    [InlineData(SKEncodedImageFormat.Bmp, "image/png")]
    public void Keeps_the_format_bmp_becomes_png(SKEncodedImageFormat format, string mediaType)
    {
        var original = format == SKEncodedImageFormat.Bmp ? Bmp(1200, 1200) : Encode(1200, 1200, format);
        var resized = ImageResizer.FitWithin(original, 1_000_000)!;
        Assert.Equal(mediaType, resized.MediaType);
        Assert.Equal(new SKSizeI(1000, 1000), SizeOf(resized.Data));
    }

    /// <summary>An uncompressed 24-bit BMP (SkiaSharp decodes BMP but doesn't write it).</summary>
    private static byte[] Bmp(int width, int height)
    {
        var row = (width * 3 + 3) & ~3;
        var pixels = row * height;
        var bmp = new byte[54 + pixels];
        void Int(int at, int value) => BitConverter.GetBytes(value).CopyTo(bmp, at);
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        Int(2, bmp.Length);
        Int(10, 54);
        Int(14, 40);
        Int(18, width);
        Int(22, height);
        bmp[26] = 1;
        bmp[28] = 24;
        Int(34, pixels);
        return bmp;
    }

    [Fact]
    public void Only_the_formats_maxwell_attaches_are_decoded()
    {
        // A 1200x1200 ICO-wrapped PNG is still an ICO: refused, not handed to a decoder Maxwell doesn't need.
        var png = Encode(1200, 1200, SKEncodedImageFormat.Png);
        byte[] ico = [0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 1, 0, 32, 0, .. BitConverter.GetBytes(png.Length), 22, 0, 0, 0, .. png];
        var error = Assert.Throws<NotSupportedException>(() => ImageResizer.FitWithin(ico, 1_000_000));
        Assert.Contains("Ico", error.Message);
    }

    private async Task<LoadedAttachment> Load(string name, byte[] data, long? maxPixels)
    {
        var path = Path.Combine(_root, name);
        await File.WriteAllBytesAsync(path, data);
        var loader = new AttachmentLoader(new AttachmentOptions { MaxImagePixels = maxPixels });
        return await loader.LoadAsync(new AttachmentReference("@" + name, path, name));
    }

    [Fact]
    public async Task With_maxImagePixels_the_attachment_is_shrunk_and_says_so()
    {
        var original = Jpeg(1400, 900);
        var loaded = await Load("shot.jpg", original, 1_000_000);

        Assert.Equal(AttachmentKind.Image, loaded.Kind);
        Assert.Equal(original.LongLength, loaded.SizeBytes); // the file on disk
        Assert.Equal(new ImageResize(1400, 900, 1247, 801, loaded.Data!.LongLength), loaded.ToInfo().Resized);
        Assert.Equal(new SKSizeI(1247, 801), SizeOf(loaded.Data));
    }

    [Fact]
    public async Task Without_it_the_image_goes_untouched()
    {
        var original = Jpeg(1400, 900);
        var loaded = await Load("shot.jpg", original, null);

        Assert.Equal(original, loaded.Data);
        Assert.Null(loaded.Resized);
    }

    [Fact]
    public async Task An_image_it_cannot_read_is_skipped_with_the_reason()
    {
        var loaded = await Load("broken.png", [1, 2, 3, 4], 1_000_000);

        Assert.Equal(AttachmentKind.Failed, loaded.Kind);
        Assert.Contains("maxImagePixels", loaded.Error);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
