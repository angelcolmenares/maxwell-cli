using Maxwell.Agents.Attachments;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;

namespace Maxwell.Agents.Tests;

/// <summary>agents.json "maxImagePixels": big @images shrunk before they reach a model that can't take them.</summary>
public sealed class ImageResizerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-resize-").FullName;

    private static byte[] Encode(int width, int height, Action<Image<Rgba32>, MemoryStream> save, ushort? orientation = null)
    {
        using var image = new Image<Rgba32>(width, height, new Rgba32(200, 30, 30));
        if (orientation is { } value)
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, value);
            image.Metadata.ExifProfile = exif;
        }

        using var stream = new MemoryStream();
        save(image, stream);
        return stream.ToArray();
    }

    private static byte[] Jpeg(int width, int height, ushort? orientation = null) => Encode(width, height, (i, s) => i.SaveAsJpeg(s), orientation);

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
        var info = Image.Identify(resized.Data);
        Assert.Equal((1247, 801), (info.Width, info.Height));
        Assert.Equal("JPEG", info.Metadata.DecodedImageFormat!.Name);
    }

    [Fact]
    public void A_phone_photo_is_turned_upright_first()
    {
        // Stored landscape with "rotate 90° clockwise" in EXIF: the photo is really portrait.
        var resized = ImageResizer.FitWithin(Jpeg(2000, 1000, orientation: 6), 500_000)!;

        Assert.True(resized.Height > resized.Width);
        Assert.Null(Image.Identify(resized.Data).Metadata.ExifProfile); // no orientation left to apply twice
    }

    [Fact]
    public void Png_stays_png_and_bmp_becomes_png()
    {
        Assert.Equal("image/png", ImageResizer.FitWithin(Encode(1200, 1200, (i, s) => i.SaveAsPng(s)), 1_000_000)!.MediaType);
        Assert.Equal("image/png", ImageResizer.FitWithin(Encode(1200, 1200, (i, s) => i.SaveAsBmp(s)), 1_000_000)!.MediaType);
        Assert.Equal("image/webp", ImageResizer.FitWithin(Encode(1200, 1200, (i, s) => i.SaveAsWebp(s)), 1_000_000)!.MediaType);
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
        Assert.Equal((1247, 801), (Image.Identify(loaded.Data).Width, Image.Identify(loaded.Data).Height));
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
