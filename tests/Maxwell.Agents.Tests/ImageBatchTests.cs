using Maxwell.Agents.Batches;
using Maxwell.Agents.Attachments;
using Maxwell.Agents.Images;
using Command = Maxwell.Agents.Attachments.ImageResizer.Command;

namespace Maxwell.Agents.Tests;

/// <summary>
/// <c>maxwell-cli image resize</c>, <c>/resize</c> and resize-images.sh: many images into another folder,
/// the originals untouched. Needs Python with Pillow (skipped without it, unless MAXWELL_REQUIRE_IMAGE_TOOLS=1).
/// </summary>
public sealed class ImageBatchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-batch-").FullName;
    private static readonly ImageResizer Pillow = new([ImageSamples.Python], []);

    private string Photos => Path.Combine(_root, "fotos");

    /// <summary>fotos/: a rotated phone photo, a small logo, a transparent PNG, a BMP, notes, a fake .jpg; fotos/viaje/ a WebP.</summary>
    private bool MakePhotos()
    {
        var (exitCode, _) = ImageSamples.Run(ImageSamples.Python, """
            import os, sys
            from PIL import Image
            root = sys.argv[1]
            os.makedirs(f"{root}/viaje", exist_ok=True)
            exif = Image.Exif(); exif[0x0112] = 6
            Image.new("RGB", (4032, 3024), (200, 0, 0)).save(f"{root}/playa.jpg", quality=90, exif=exif.tobytes())
            Image.new("RGB", (800, 600), (0, 200, 0)).save(f"{root}/logo.png")
            Image.new("RGBA", (3000, 2000), (0, 0, 255, 0)).save(f"{root}/transparente.png")
            Image.new("RGB", (2000, 2000), (9, 9, 9)).save(f"{root}/vieja.bmp")
            Image.new("RGB", (2400, 1600), (0, 0, 200)).save(f"{root}/viaje/montaña.webp")
            open(f"{root}/notas.txt", "w").write("x")
            open(f"{root}/falsa.jpg", "w").write("not an image")
            """, Photos);
        if (exitCode != 0 && Environment.GetEnvironmentVariable("MAXWELL_REQUIRE_IMAGE_TOOLS") == "1")
        {
            Assert.Fail("Python with Pillow must be installed: MAXWELL_REQUIRE_IMAGE_TOOLS=1");
        }

        return exitCode == 0;
    }

    private async Task<(ImageBatchResult Result, List<ImageBatchItem> Items)> Run(ImageBatchRequest request, ImageResizer? resizer = null)
    {
        var items = new List<ImageBatchItem>();
        var result = await ImageBatch.RunAsync(request with { WorkingDirectory = _root }, resizer ?? Pillow, items.Add);
        return (result, items);
    }

    private static ImageBatchRequest MaxSide(long size, params string[] sources) => new() { Sources = sources, Limit = ResizeLimit.MaxSide, Size = size };

    private ImageHeader Header(string relative) => ImageHeader.Read(File.ReadAllBytes(Path.Combine(_root, relative)))!;

    [Fact]
    public async Task A_folder_goes_to_folder_resized_next_to_it()
    {
        if (!MakePhotos())
        {
            return;
        }

        var before = Directory.GetFiles(Photos, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);
        var (result, items) = await Run(MaxSide(1600, "fotos"));

        // In the sources' order; the subfolder only with --recursive; notes.txt ignored, falsa.jpg reported.
        Assert.Equal(["fotos/falsa.jpg", "fotos/logo.png", "fotos/playa.jpg", "fotos/transparente.png", "fotos/vieja.bmp"],
            items.Select(i => i.Source.Replace('\\', '/')));
        Assert.Equal((3, 0, 1, 1, 0, 1), (result.Resized, result.Converted, result.Copied, result.Skipped, result.Failed, result.Ignored));
        Assert.Equal("fotos-resized" + Path.DirectorySeparatorChar, result.OutputDirectory);
        Assert.Equal("3 resized, 1 copied, 1 skipped, 0 failed → fotos-resized/ (1 other file ignored) - with Pillow".Replace('/', Path.DirectorySeparatorChar), result.Summary());

        Assert.Equal(new ImageHeader(ImageFormat.Jpeg, 1200, 1600), Header("fotos-resized/playa.jpg")); // upright, no EXIF left
        Assert.Equal(new ImageHeader(ImageFormat.Png, 1600, 1066), Header("fotos-resized/transparente.png"));
        Assert.Equal(new ImageHeader(ImageFormat.Png, 1600, 1600), Header("fotos-resized/vieja.png")); // BMP → PNG
        Assert.Equal(File.ReadAllBytes(Path.Combine(Photos, "logo.png")), File.ReadAllBytes(Path.Combine(_root, "fotos-resized", "logo.png"))); // fits: copied as is
        Assert.False(Directory.Exists(Path.Combine(_root, "fotos-resized", "viaje")));

        // The originals are untouched.
        Assert.All(before, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key)));
    }

    [Fact]
    public async Task Existing_files_are_kept_unless_overwrite()
    {
        if (!MakePhotos())
        {
            return;
        }

        await Run(MaxSide(1600, "fotos"));
        var (again, items) = await Run(MaxSide(1000, "fotos"));
        Assert.Equal((0, 5), (again.Resized + again.Copied, again.Skipped));
        Assert.Contains(items, i => i.Detail.EndsWith("playa.jpg already exists (--overwrite replaces it)"));
        Assert.Equal(1200, Header("fotos-resized/playa.jpg").Width);

        var (replaced, _) = await Run(MaxSide(1000, "fotos") with { Overwrite = true });
        Assert.Equal(3, replaced.Resized);
        Assert.Equal(new ImageHeader(ImageFormat.Jpeg, 750, 1000), Header("fotos-resized/playa.jpg"));
    }

    [Fact]
    public async Task Recursive_keeps_the_subfolders_and_format_converts_everything()
    {
        if (!MakePhotos())
        {
            return;
        }

        var (result, items) = await Run(new ImageBatchRequest
        {
            Sources = ["fotos"], Limit = ResizeLimit.Width, Size = 800, OutputDirectory = "web", Format = ImageFormat.Jpeg, Quality = 80, Recursive = true,
        });

        Assert.Equal((4, 1, 0), (result.Resized, result.Converted, result.Copied)); // logo fits: re-encoded as JPEG at its size
        Assert.Equal(new ImageHeader(ImageFormat.Jpeg, 800, 1066), Header("web/playa.jpg")); // 800 wide as displayed
        Assert.Equal(new ImageHeader(ImageFormat.Jpeg, 800, 533), Header("web/viaje/montaña.jpg"));
        Assert.Equal(new ImageHeader(ImageFormat.Jpeg, 800, 600), Header("web/logo.jpg"));
        Assert.Contains(items, i => i.Source.EndsWith("logo.png") && i.Status == ImageBatchStatus.Converted && i.Detail.Contains("PNG → JPEG"));

        // A fully transparent PNG as JPEG: white, not black.
        var white = ImageSamples.Run(ImageSamples.Python, "import sys; from PIL import Image; print(Image.open(sys.argv[1]).getpixel((10, 10)))", Path.Combine(_root, "web", "transparente.jpg"));
        Assert.Equal("(255, 255, 255)", white.Output.Trim());
    }

    [Fact]
    public async Task The_output_folder_inside_a_recursive_source_isnt_resized_again()
    {
        if (!MakePhotos())
        {
            return;
        }

        var request = new ImageBatchRequest { Sources = ["fotos"], Limit = ResizeLimit.MaxSide, Size = 500, OutputDirectory = "fotos/small", Recursive = true };
        await Run(request);
        var (second, items) = await Run(request with { Overwrite = true });
        Assert.DoesNotContain(items, i => i.Source.Contains("small"));
        Assert.Equal(6, second.Resized + second.Skipped); // the same six, not the results
    }

    [Fact]
    public async Task Two_images_that_would_become_the_same_file_and_mistakes_in_the_request()
    {
        if (!MakePhotos())
        {
            return;
        }

        File.Copy(Path.Combine(Photos, "logo.png"), Path.Combine(Photos, "playa.png"));
        var (result, items) = await Run(MaxSide(100, "fotos") with { Format = ImageFormat.Jpeg, OutputDirectory = "out" });
        Assert.Equal(1, result.Failed);
        Assert.Contains(items, i => i.Status == ImageBatchStatus.Failed && i.Detail.Contains("also becomes"));

        await Assert.ThrowsAsync<FileBatchException>(() => Run(MaxSide(100, "fotos") with { OutputDirectory = "fotos" })); // the source folder
        await Assert.ThrowsAsync<FileBatchException>(() => Run(MaxSide(100, "fotos/logo.png"))); // no default for files
        await Assert.ThrowsAsync<FileBatchException>(() => Run(MaxSide(100, "nowhere")));
    }

    [Fact]
    public async Task Without_a_tool_nothing_is_written_and_it_says_what_to_install()
    {
        if (!MakePhotos())
        {
            return;
        }

        var none = new ImageResizer([new Command("no-such-python-for-maxwell")], [new Command("no-such-magick-for-maxwell")]);
        var error = await Assert.ThrowsAsync<FileBatchException>(() => Run(MaxSide(1600, "fotos"), none));
        Assert.StartsWith("3 images need resizing, but no Python found", error.Message);
        Assert.Contains("pip install Pillow", error.Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "fotos-resized")));
    }

    [Theory]
    [InlineData(ResizeLimit.MaxSide, 1000, 4032, 3024, 6, 0.248)]
    [InlineData(ResizeLimit.Width, 1000, 4032, 3024, 6, 0.331)] // displayed 3024 wide
    [InlineData(ResizeLimit.Width, 1000, 4032, 3024, 1, 0.248)]
    [InlineData(ResizeLimit.Height, 5000, 4032, 3024, 1, 1.653)] // fits: never enlarged
    public void Scale_uses_the_size_as_displayed(ResizeLimit limit, long size, int width, int height, int orientation, double expected) =>
        Assert.Equal(expected, ImageBatch.Scale(new ImageHeader(ImageFormat.Jpeg, width, height, orientation), limit, size), precision: 3);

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
