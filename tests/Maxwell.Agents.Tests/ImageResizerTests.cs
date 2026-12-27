using System.Diagnostics;
using System.Text.Json;
using Maxwell.Agents.Attachments;
using Command = Maxwell.Agents.Attachments.ImageResizer.Command;

namespace Maxwell.Agents.Tests;

/// <summary>
/// Test images, made once with Pillow (the tests that need them are skipped where Python with Pillow
/// isn't installed; CI installs it, and ImageMagick).
/// </summary>
public sealed class ImageSamples : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("maxwell-images-").FullName;

    public static Command Python { get; } = new(OperatingSystem.IsWindows() ? "python" : "python3");

    public bool Available { get; }

    public ImageSamples()
    {
        // Four quadrants - red, green / blue, white - so every orientation looks different.
        Available = Run(Python, """
            import sys
            from PIL import Image
            root = sys.argv[1]
            def quadrants(w, h, mode="RGB"):
                im = Image.new(mode, (w, h))
                for i, color in enumerate([(255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 255, 255)]):
                    x, y = i % 2 * w // 2, i // 2 * h // 2
                    im.paste(color, (x, y, x + w // 2, y + h // 2))
                return im
            for o in range(1, 9):
                exif = Image.Exif(); exif[0x0112] = o
                quadrants(400, 200).save(f"{root}/orientation-{o}.jpg", "JPEG", quality=95, exif=exif.tobytes())
            quadrants(1400, 900).save(f"{root}/shot.jpg", "JPEG", quality=95)
            quadrants(1400, 900).save(f"{root}/progressive.jpg", "JPEG", quality=95, progressive=True)
            quadrants(1400, 900).save(f"{root}/shot.png")
            quadrants(1200, 1200).save(f"{root}/lossy.webp", "WEBP", quality=90)
            quadrants(1200, 1200).save(f"{root}/lossless.webp", "WEBP", lossless=True)
            quadrants(1200, 1200, "RGBA").save(f"{root}/alpha.webp", "WEBP", quality=90)
            quadrants(1200, 1200).convert("P").save(f"{root}/shot.gif")
            quadrants(1200, 1200).save(f"{root}/shot.bmp")
            quadrants(1200, 1200).save(f"{root}/shot.tiff")
            quadrants(100, 100).save(f"{root}/small.png")
            """, Root).ExitCode == 0;
    }

    public byte[] this[string name] => File.ReadAllBytes(Path.Combine(Root, name));

    /// <summary>The colors at these relative points of an image, as indexes of the four quadrant colors.</summary>
    public int[] Colors(byte[] image, params (double X, double Y)[] points)
    {
        var file = Path.Combine(Root, "probe-" + Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(file, image);
        var (_, output) = Run(Python, """
            import sys, json
            from PIL import Image
            im = Image.open(sys.argv[1]).convert("RGB")
            palette = [(255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 255, 255)]
            points = json.loads(sys.argv[2])
            def nearest(c):
                return min(range(4), key=lambda i: sum(abs(a - b) for a, b in zip(palette[i], c)))
            print(json.dumps([nearest(im.getpixel((int(x * im.width), int(y * im.height)))) for x, y in points]))
            """, file, JsonSerializer.Serialize(points.Select(p => new[] { p.X, p.Y })));
        return JsonSerializer.Deserialize<int[]>(output)!;
    }

    public static (int ExitCode, string Output) Run(Command command, string script, params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo(command.FileName) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in command.Arguments.Concat(["-c", script]).Concat(arguments))
            {
                start.ArgumentList.Add(argument);
            }

            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (-1, string.Empty);
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>agents.json "maxImagePixels": big @images shrunk - with Pillow or ImageMagick - before they reach the model.</summary>
public sealed class ImageResizerTests(ImageSamples samples) : IClassFixture<ImageSamples>, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-resize-").FullName;

    private static readonly Command[] Magicks = OperatingSystem.IsWindows() ? [new("magick")] : [new("magick"), new("convert")];
    private static readonly ImageResizer PillowOnly = new([ImageSamples.Python], []);
    private static readonly ImageResizer MagickOnly = new([], Magicks);

    private static bool MagickInstalled { get; } = Magicks.Any(m => Probe(m));

    private static bool Probe(Command command)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(command.FileName, "-version") { RedirectStandardOutput = true })!;
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return output.Contains("ImageMagick");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>The resizer for a tool, or null when that tool isn't installed here (the test is then skipped).</summary>
    private ImageResizer? With(string tool)
    {
        var resizer = tool == "Pillow"
            ? samples.Available ? PillowOnly : null
            : samples.Available && MagickInstalled ? MagickOnly : null;
        if (resizer is null && Environment.GetEnvironmentVariable("MAXWELL_REQUIRE_IMAGE_TOOLS") == "1")
        {
            Assert.Fail($"{tool} (and Python with Pillow, for the test images) must be installed: MAXWELL_REQUIRE_IMAGE_TOOLS=1");
        }

        return resizer;
    }

    [Theory]
    [InlineData(1400, 900, 1_000_000, 1247, 801)] // the screenshot that crashes loom-serve
    [InlineData(4032, 3024, 1_000_000, 1154, 866)] // a phone photo
    [InlineData(3000, 10, 1000, 547, 1)] // never below 1 pixel
    public void The_target_keeps_the_proportions_within_the_limit(int width, int height, long max, int expectedWidth, int expectedHeight)
    {
        Assert.Equal((expectedWidth, expectedHeight), ImageResizer.TargetSize(width, height, max));
        Assert.True((long)expectedWidth * expectedHeight <= max);
    }

    // ---- Reading the size from the header ------------------------------------------------------

    [Theory]
    [InlineData("shot.jpg", ImageFormat.Jpeg, 1400, 900)]
    [InlineData("progressive.jpg", ImageFormat.Jpeg, 1400, 900)]
    [InlineData("orientation-6.jpg", ImageFormat.Jpeg, 400, 200, 6)] // EXIF before the frame header; stored size
    [InlineData("shot.png", ImageFormat.Png, 1400, 900)]
    [InlineData("lossy.webp", ImageFormat.Webp, 1200, 1200)]
    [InlineData("lossless.webp", ImageFormat.Webp, 1200, 1200)]
    [InlineData("alpha.webp", ImageFormat.Webp, 1200, 1200)]
    [InlineData("shot.gif", ImageFormat.Gif, 1200, 1200)]
    [InlineData("shot.bmp", ImageFormat.Bmp, 1200, 1200)]
    public void The_header_gives_the_format_and_size(string file, ImageFormat format, int width, int height, int orientation = 1)
    {
        if (!samples.Available)
        {
            return;
        }

        Assert.Equal(new ImageHeader(format, width, height, orientation), ImageHeader.Read(samples[file]));
    }

    [Fact]
    public void Anything_else_has_no_header()
    {
        Assert.Null(ImageHeader.Read("not an image at all"u8));
        Assert.Null(ImageHeader.Read([0x89, (byte)'P', (byte)'N', (byte)'G'])); // cut short
        Assert.Null(ImageHeader.Read([0xFF, 0xD8, 0xFF, 0xE0, 0x00])); // a JPEG cut inside a segment
        if (samples.Available)
        {
            Assert.Null(ImageHeader.Read(samples["shot.tiff"]));
        }
    }

    // ---- Shrinking -----------------------------------------------------------------------------

    [Theory]
    [InlineData("Pillow")]
    [InlineData("ImageMagick")]
    public async Task An_image_that_fits_is_sent_as_it_is(string tool)
    {
        if (With(tool) is not { } resizer)
        {
            return;
        }

        Assert.Null(await resizer.FitWithinAsync(samples["shot.jpg"], 1400 * 900));
    }

    [Theory]
    [InlineData("Pillow", "shot.jpg", "image/jpeg")]
    [InlineData("ImageMagick", "shot.jpg", "image/jpeg")]
    [InlineData("Pillow", "shot.png", "image/png")]
    [InlineData("ImageMagick", "shot.png", "image/png")]
    public async Task A_big_image_keeps_its_proportions_and_format(string tool, string file, string mediaType)
    {
        if (With(tool) is not { } resizer)
        {
            return;
        }

        var resized = (await resizer.FitWithinAsync(samples[file], 1_000_000))!;

        Assert.Equal((mediaType, 1400, 900, tool), (resized.MediaType, resized.OriginalWidth, resized.OriginalHeight, resized.Tool));
        Assert.Equal((1247, 801), (resized.Width, resized.Height)); // never over the limit, however a tool rounds
        Assert.Equal((resized.Width, resized.Height), (ImageHeader.Read(resized.Data)!.Width, ImageHeader.Read(resized.Data)!.Height));
        Assert.Equal([0, 1, 2, 3], samples.Colors(resized.Data, (0.25, 0.25), (0.75, 0.25), (0.25, 0.75), (0.75, 0.75)));
    }

    [Theory]
    [InlineData("Pillow", "lossy.webp", "image/webp")]
    [InlineData("ImageMagick", "lossy.webp", "image/webp")]
    [InlineData("Pillow", "shot.gif", "image/png")]
    [InlineData("ImageMagick", "shot.gif", "image/png")]
    [InlineData("Pillow", "shot.bmp", "image/png")]
    [InlineData("ImageMagick", "shot.bmp", "image/png")]
    public async Task WebP_stays_WebP_GIF_and_BMP_become_PNG(string tool, string file, string mediaType)
    {
        if (With(tool) is not { } resizer)
        {
            return;
        }

        // ImageMagick builds without a WebP delegate exist; Pillow then has done the job anyway in real use.
        ImageResizer.Resized? resized;
        try
        {
            resized = await resizer.FitWithinAsync(samples[file], 1_000_000);
        }
        catch (ImageResizeException) when (tool == "ImageMagick" && file.EndsWith(".webp"))
        {
            return;
        }

        Assert.Equal(mediaType, resized!.MediaType);
        Assert.Equal((1000, 1000), (resized.Width, resized.Height));
    }

    // Displayed corners (top-left, top-right, bottom-left, bottom-right) as quadrant indexes.
    public static TheoryData<string, int, int[]> Orientations()
    {
        int[][] corners = [[0, 1, 2, 3], [1, 0, 3, 2], [3, 2, 1, 0], [2, 3, 0, 1], [0, 2, 1, 3], [2, 0, 3, 1], [3, 1, 2, 0], [1, 3, 0, 2]];
        var data = new TheoryData<string, int, int[]>();
        foreach (var tool in new[] { "Pillow", "ImageMagick" })
        {
            for (var orientation = 1; orientation <= 8; orientation++)
            {
                data.Add(tool, orientation, corners[orientation - 1]);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Orientations))]
    public async Task A_phone_photo_is_turned_upright(string tool, int orientation, int[] corners)
    {
        if (With(tool) is not { } resizer)
        {
            return;
        }

        var resized = (await resizer.FitWithinAsync(samples[$"orientation-{orientation}.jpg"], 20_000))!;

        var turned = orientation >= 5;
        Assert.Equal(turned ? (200, 400) : (400, 200), (resized.OriginalWidth, resized.OriginalHeight));
        Assert.Equal(turned ? (100, 200) : (200, 100), (resized.Width, resized.Height));
        Assert.Equal(corners, samples.Colors(resized.Data, (0.25, 0.25), (0.75, 0.25), (0.25, 0.75), (0.75, 0.75)));
    }

    [Fact]
    public async Task ImageMagick_takes_over_when_Pillow_fails()
    {
        if (!samples.Available || !MagickInstalled)
        {
            return;
        }

        // A "python" that runs but can't do the job - an old or broken install.
        var resizer = new ImageResizer([new Command(ImageSamples.Python.FileName, "-c", "print('maxwell-pillow'); import sys; sys.exit(3)", "--")], Magicks);
        var resized = await resizer.FitWithinAsync(samples["shot.png"], 1_000_000);
        Assert.Equal("ImageMagick", resized!.Tool);
    }

    [Fact]
    public async Task Without_a_tool_it_says_what_to_install()
    {
        var nothing = new ImageResizer([new Command("no-such-python-for-maxwell")], [new Command("no-such-magick-for-maxwell")]);
        var error = await Assert.ThrowsAsync<ImageResizeException>(() => nothing.FitWithinAsync(BigPng(), 1_000_000));
        Assert.Contains("no Python found (tried no-such-python-for-maxwell)", error.Message);
        Assert.Contains("no ImageMagick found", error.Message);
        Assert.Contains("MAXWELL_PYTHON", error.Message);

        if (samples.Available)
        {
            // -S: no site-packages, so a real Python without Pillow.
            var noPillow = new ImageResizer([new Command(ImageSamples.Python.FileName, "-S")], []);
            error = await Assert.ThrowsAsync<ImageResizeException>(() => noPillow.FitWithinAsync(BigPng(), 1_000_000));
            Assert.Contains("Pillow isn't installed for", error.Message);
            Assert.Contains("-m pip install Pillow", error.Message);
        }
    }

    /// <summary>Just a PNG header claiming 2000x2000: enough to need shrinking, without any image tool.</summary>
    private static byte[] BigPng() =>
        [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8, 0, 0, 0x07, 0xD0, 0, 0, 0x07, 0xD0, 8, 2, 0, 0, 0];

    // ---- The attachment loader -----------------------------------------------------------------

    private async Task<LoadedAttachment> Load(string name, byte[] data, long? maxPixels, ImageResizer? resizer = null)
    {
        var path = Path.Combine(_root, name);
        await File.WriteAllBytesAsync(path, data);
        var loader = new AttachmentLoader(new AttachmentOptions { MaxImagePixels = maxPixels, ImageResizer = resizer ?? ImageResizer.Default });
        return await loader.LoadAsync(new AttachmentReference("@" + name, path, name));
    }

    [Fact]
    public async Task With_maxImagePixels_the_attachment_is_shrunk_and_says_so()
    {
        if (!samples.Available)
        {
            return;
        }

        var original = samples["shot.jpg"];
        var loaded = await Load("shot.jpg", original, 1_000_000, PillowOnly);

        Assert.Equal(AttachmentKind.Image, loaded.Kind);
        Assert.Equal(original.LongLength, loaded.SizeBytes); // the file on disk
        Assert.Equal(new ImageResize(1400, 900, 1247, 801, loaded.Data!.LongLength, "Pillow"), loaded.ToInfo().Resized);
    }

    [Fact]
    public async Task Without_it_or_when_it_fits_the_image_goes_untouched()
    {
        var png = BigPng();
        Assert.Equal(png, (await Load("a.png", png, null)).Data);
        Assert.Equal(png, (await Load("b.png", png, 2000 * 2000, new ImageResizer([], []))).Data); // fits: no tool needed
    }

    [Fact]
    public async Task What_it_cannot_shrink_is_skipped_with_the_reason()
    {
        var noTools = new ImageResizer([new Command("no-such-python-for-maxwell")], [new Command("no-such-magick-for-maxwell")]);
        var loaded = await Load("big.png", BigPng(), 1_000_000, noTools);
        Assert.Equal(AttachmentKind.Failed, loaded.Kind);
        Assert.StartsWith("it's 2000x2000, over this agent's 1,000,000 pixels (agents.json \"maxImagePixels\"), and Maxwell can't resize it", loaded.Error);

        loaded = await Load("fake.png", "MZ - not an image"u8.ToArray(), 1_000_000, noTools);
        Assert.Equal(AttachmentKind.Failed, loaded.Kind);
        Assert.Contains("aren't a PNG, JPEG, GIF, WebP or BMP image", loaded.Error);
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
