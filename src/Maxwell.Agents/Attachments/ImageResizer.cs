using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Maxwell.Agents.Attachments;

/// <summary>Why an image couldn't be shrunk: no tool for it, or the tools failed on it.</summary>
public sealed class ImageResizeException(string message) : Exception(message);

/// <summary>
/// Shrinks an image to at most a number of pixels before it goes to the model (agents.json
/// <c>maxImagePixels</c>) - some servers crash or crawl on big images (Loom's <c>loom-serve</c> falls
/// over above about 1.2 megapixels). Maxwell ships no image library: it uses what's installed -
/// Python with Pillow first, then ImageMagick - and says what's missing when neither is there.
///
/// Either way the image keeps its proportions, is never enlarged, is turned upright by its EXIF
/// orientation, and loses its metadata except the color profile. JPEG stays JPEG (quality 90), PNG and
/// WebP keep their format, GIF (its first frame) and BMP become PNG. The tools are always told the
/// input's real format, read from its first bytes - never left to guess, so a file that claims to be
/// a photo can't reach some other decoder.
/// </summary>
public sealed class ImageResizer
{
    /// <summary>A shrunk image: what to send, its size before and after (as displayed), and which tool did it.</summary>
    public sealed record Resized(byte[] Data, string MediaType, int OriginalWidth, int OriginalHeight, int Width, int Height, string Tool);

    /// <summary>A command that may be installed: the program and the arguments that always come first (<c>py -3</c>).</summary>
    public sealed record Command(string FileName, params string[] Arguments)
    {
        public override string ToString() => string.Join(' ', [FileName, .. Arguments]);
    }

    public const string PythonVariable = "MAXWELL_PYTHON";
    public const string MagickVariable = "MAXWELL_MAGICK";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>Looks for the tools once per process, the first time an image needs shrinking.</summary>
    public static ImageResizer Default { get; } = new(DefaultPythons(), DefaultMagicks());

    private readonly IReadOnlyList<Command> _pythons;
    private readonly IReadOnlyList<Command> _magicks;
    private readonly Lazy<Task<Tools>> _tools;

    public ImageResizer(IReadOnlyList<Command> pythons, IReadOnlyList<Command> magicks)
    {
        _pythons = pythons;
        _magicks = magicks;
        _tools = new Lazy<Task<Tools>>(DetectAsync);
    }

    private static IReadOnlyList<Command> DefaultPythons() =>
        Environment.GetEnvironmentVariable(PythonVariable) is { Length: > 0 } python
            ? [new Command(python)]
            : OperatingSystem.IsWindows()
                ? [new Command("python"), new Command("py", "-3"), new Command("python3")]
                : [new Command("python3"), new Command("python")];

    // ImageMagick 7 is "magick"; 6 is "convert" - not on Windows, where convert.exe converts file systems.
    private static IReadOnlyList<Command> DefaultMagicks() =>
        Environment.GetEnvironmentVariable(MagickVariable) is { Length: > 0 } magick
            ? [new Command(magick)]
            : OperatingSystem.IsWindows() ? [new Command("magick")] : [new Command("magick"), new Command("convert")];

    /// <summary>
    /// The image shrunk to fit <paramref name="maxPixels"/>, or null when it already fits (send it as it is).
    /// JPEG stays JPEG and WebP stays WebP; everything else becomes PNG.
    /// </summary>
    /// <exception cref="ImageResizeException">It doesn't fit and couldn't be shrunk; the message says why.</exception>
    public async Task<Resized?> FitWithinAsync(byte[] data, long maxPixels, CancellationToken cancellationToken = default)
    {
        var header = ImageHeader.Read(data) ?? throw new ImageResizeException("its contents aren't a PNG, JPEG, GIF, WebP or BMP image");
        if (header.Pixels <= maxPixels)
        {
            return null;
        }

        var (width, height) = TargetSize(header.Width, header.Height, maxPixels);
        return await ResizeAsync(data, header, width, height, DefaultOutput(header.Format), quality: 90, cancellationToken);
    }

    /// <summary>What an image is written as when no format is asked for: JPEG and WebP stay; GIF and BMP become PNG.</summary>
    public static ImageFormat DefaultOutput(ImageFormat input) => input switch
    {
        ImageFormat.Jpeg => ImageFormat.Jpeg,
        ImageFormat.Webp => ImageFormat.Webp,
        _ => ImageFormat.Png,
    };

    /// <summary>
    /// Writes the image at <paramref name="width"/> x <paramref name="height"/> - its size <em>as stored</em>,
    /// before the EXIF orientation turns it upright - as <paramref name="output"/> (JPEG, PNG or WebP;
    /// transparency over white for JPEG). Pillow first, then ImageMagick.
    /// </summary>
    /// <exception cref="ImageResizeException">No tool, or every tool failed; the message says why.</exception>
    public async Task<Resized> ResizeAsync(byte[] data, ImageHeader header, int width, int height, ImageFormat output, int quality, CancellationToken cancellationToken = default)
    {
        if (output is not (ImageFormat.Jpeg or ImageFormat.Png or ImageFormat.Webp))
        {
            throw new ArgumentOutOfRangeException(nameof(output), output, "JPEG, PNG or WebP");
        }

        if (await MissingToolsAsync(cancellationToken) is { } missing)
        {
            throw new ImageResizeException("Maxwell can't resize it: " + missing);
        }

        var tools = await _tools.Value.WaitAsync(cancellationToken);

        var job = new Job(header, width, height, output, quality);
        var failures = new List<string>();
        foreach (var (tool, name, run) in new (Command?, string, Func<Command, Job, byte[], CancellationToken, Task<byte[]>>)[]
                 {
                     (tools.Pillow, "Pillow", RunPillowAsync),
                     (tools.Magick, "ImageMagick", RunMagickAsync),
                 })
        {
            if (tool is null)
            {
                continue;
            }

            try
            {
                var written = await run(tool, job, data, cancellationToken);
                var result = ImageHeader.Read(written) ?? throw new ImageResizeException("it didn't write an image");
                return new Resized(written, MediaTypeOf(result.Format), header.UprightWidth, header.UprightHeight, result.Width, result.Height, name);
            }
            catch (ImageResizeException ex)
            {
                failures.Add($"{name} ({tool}): {ex.Message}");
            }
        }

        throw new ImageResizeException("resizing it failed - " + string.Join("; ", failures));
    }

    /// <summary>Null when Pillow or ImageMagick is there; otherwise what's missing and how to install it.</summary>
    public async Task<string?> MissingToolsAsync(CancellationToken cancellationToken = default)
    {
        var tools = await _tools.Value.WaitAsync(cancellationToken);
        return tools.Pillow is null && tools.Magick is null
            ? $"{tools.PythonNote}; {tools.MagickNote}. Install Pillow (pip install Pillow) or ImageMagick - or point {PythonVariable} / {MagickVariable} at one"
            : null;
    }

    private sealed record Job(ImageHeader Header, int Width, int Height, ImageFormat Output, int Quality);

    public static string MediaTypeOf(ImageFormat format) => format switch
    {
        ImageFormat.Jpeg => "image/jpeg",
        ImageFormat.Webp => "image/webp",
        ImageFormat.Gif => "image/gif",
        ImageFormat.Bmp => "image/bmp",
        _ => "image/png",
    };

    private static string Invariant(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    // ---- Pillow --------------------------------------------------------------------------------

    private const string PillowProbe = "import PIL, PIL.Image, PIL.ImageOps; print('maxwell-pillow', PIL.__version__)";

    /// <summary>
    /// argv: width, height (as stored), input format (PNG, JPEG, GIF, WEBP, BMP), output format (JPEG, PNG,
    /// WEBP), quality. Image on stdin, result on stdout. Resized as stored, then turned upright by the
    /// EXIF orientation - like ImageMagick below, so both give the same size.
    /// </summary>
    private const string PillowScript = """
        import io, sys
        from PIL import Image
        w, h, fmt, out, quality = int(sys.argv[1]), int(sys.argv[2]), sys.argv[3], sys.argv[4], int(sys.argv[5])
        im = Image.open(io.BytesIO(sys.stdin.buffer.read()), formats=[fmt])
        icc = im.info.get("icc_profile")
        orientation = im.getexif().get(0x0112, 1)
        if im.mode in ("P", "1", "PA"):
            im = im.convert("RGBA")
        elif im.mode == "CMYK" and out != "JPEG":
            im = im.convert("RGB")
        if im.size != (w, h):
            im = im.resize((w, h), Image.LANCZOS)
        T = getattr(Image, "Transpose", Image)
        turn = {2: T.FLIP_LEFT_RIGHT, 3: T.ROTATE_180, 4: T.FLIP_TOP_BOTTOM, 5: T.TRANSPOSE,
                6: T.ROTATE_270, 7: T.TRANSVERSE, 8: T.ROTATE_90}.get(orientation)
        if turn is not None:
            im = im.transpose(turn)
        if out == "JPEG" and im.mode in ("RGBA", "LA"):
            background = Image.new("RGB", im.size, (255, 255, 255))
            background.paste(im.convert("RGBA"), mask=im.convert("RGBA").getchannel("A"))
            im = background
        elif out == "JPEG" and im.mode not in ("RGB", "L", "CMYK"):
            im = im.convert("RGB")
        options = {"quality": quality} if out in ("JPEG", "WEBP") else {}
        if icc:
            options["icc_profile"] = icc
        buffer = io.BytesIO()
        im.save(buffer, out, **options)
        sys.stdout.buffer.write(buffer.getvalue())
        """;

    private static Task<byte[]> RunPillowAsync(Command python, Job job, byte[] data, CancellationToken cancellationToken) =>
        RunToolAsync(
            python,
            ["-I", "-c", PillowScript, Invariant(job.Width), Invariant(job.Height), job.Header.Format.ToString().ToUpperInvariant(), job.Output.ToString().ToUpperInvariant(), Invariant(job.Quality)],
            data,
            cancellationToken);

    // ---- ImageMagick ---------------------------------------------------------------------------

    private static Task<byte[]> RunMagickAsync(Command magick, Job job, byte[] data, CancellationToken cancellationToken)
    {
        var input = job.Header.Format switch
        {
            ImageFormat.Gif => "gif:-[0]",
            _ => job.Header.Format.ToString().ToLowerInvariant() + ":-",
        };

        // The exact size, computed by Maxwell: ImageMagick's own area limit (N@) rounds up and can go a few
        // pixels over. Resized as stored, then turned upright (the orientation survives the resize).
        // +profile drops every profile but the color one.
        List<string> arguments = [input, "-resize", $"{job.Width}x{job.Height}!", "-auto-orient"];
        if (job.Output == ImageFormat.Jpeg)
        {
            arguments.AddRange(["-background", "white", "-alpha", "remove", "-alpha", "off"]);
        }

        arguments.AddRange(["+profile", "!icc,*", "-quality", Invariant(job.Quality), job.Output.ToString().ToLowerInvariant() + ":-"]);
        return RunToolAsync(magick, [.. arguments], data, cancellationToken);
    }

    /// <summary>The largest size with the same proportions and at most <paramref name="maxPixels"/> pixels.</summary>
    internal static (int Width, int Height) TargetSize(int width, int height, long maxPixels)
    {
        var scale = Math.Sqrt((double)maxPixels / ((long)width * height));
        return (Math.Max(1, (int)Math.Floor(width * scale)), Math.Max(1, (int)Math.Floor(height * scale)));
    }

    // ---- Finding and running the tools ---------------------------------------------------------

    private sealed record Tools(Command? Pillow, string PythonNote, Command? Magick, string MagickNote);

    private async Task<Tools> DetectAsync()
    {
        Command? pillow = null;
        string? pythonWithoutPillow = null;
        foreach (var python in _pythons)
        {
            var probe = await TryRunAsync(python, ["-I", "-c", PillowProbe]);
            if (probe is null)
            {
                continue;
            }

            if (probe.Value.Stdout.Contains("maxwell-pillow", StringComparison.Ordinal))
            {
                pillow = python;
                break;
            }

            // A real Python without Pillow - not the Windows Store's "python" stub, which prints how to install Python.
            if (probe.Value.Stderr.Contains("No module named", StringComparison.Ordinal))
            {
                pythonWithoutPillow ??= python.ToString();
            }
        }

        var pythonNote = pillow is not null ? $"Pillow via {pillow}"
            : pythonWithoutPillow is not null ? $"Pillow isn't installed for {pythonWithoutPillow} ({pythonWithoutPillow} -m pip install Pillow)"
            : $"no Python found (tried {string.Join(", ", _pythons)})";

        Command? magick = null;
        foreach (var candidate in _magicks)
        {
            var probe = await TryRunAsync(candidate, ["-version"]);
            if (probe is { } result && result.Stdout.Contains("ImageMagick", StringComparison.Ordinal))
            {
                magick = candidate;
                break;
            }
        }

        var magickNote = magick is not null ? $"ImageMagick via {magick}" : $"no ImageMagick found (tried {string.Join(", ", _magicks)})";
        return new Tools(pillow, pythonNote, magick, magickNote);
    }

    /// <summary>Runs a probe; null when the program isn't there (or hangs).</summary>
    private static async Task<(string Stdout, string Stderr)?> TryRunAsync(Command command, string[] arguments)
    {
        try
        {
            var (_, stdout, stderr) = await RunAsync(command, arguments, [], CancellationToken.None);
            return (Encoding.UTF8.GetString(stdout), stderr);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or TimeoutException)
        {
            return null;
        }
    }

    private static async Task<byte[]> RunToolAsync(Command command, string[] arguments, byte[] input, CancellationToken cancellationToken)
    {
        int exitCode;
        byte[] stdout;
        string stderr;
        try
        {
            (exitCode, stdout, stderr) = await RunAsync(command, arguments, input, cancellationToken);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or TimeoutException)
        {
            throw new ImageResizeException(ex.Message);
        }

        if (exitCode != 0)
        {
            var lines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            throw new ImageResizeException($"exit code {exitCode}{(lines.Length > 0 ? ": " + lines[^1] : string.Empty)}");
        }

        return stdout;
    }

    private static async Task<(int ExitCode, byte[] Stdout, string Stderr)> RunAsync(Command command, string[] arguments, byte[] input, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(command.FileName)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in command.Arguments.Concat(arguments))
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{command} didn't start");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            var stdout = new MemoryStream();
            var reading = process.StandardOutput.BaseStream.CopyToAsync(stdout, timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(input, timeout.Token);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It exited without reading everything; its exit code and stderr say why.
            }

            await Task.WhenAll(reading, errors);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, stdout.ToArray(), await errors);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Kill(process);
            throw new TimeoutException($"{command} took more than {Timeout.TotalSeconds:N0}s");
        }
        catch
        {
            Kill(process);
            throw;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
    }
}
