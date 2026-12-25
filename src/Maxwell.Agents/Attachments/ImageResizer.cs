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
    /// </summary>
    /// <exception cref="ImageResizeException">It doesn't fit and couldn't be shrunk; the message says why.</exception>
    public async Task<Resized?> FitWithinAsync(byte[] data, long maxPixels, CancellationToken cancellationToken = default)
    {
        var header = ImageHeader.Read(data) ?? throw new ImageResizeException("its contents aren't a PNG, JPEG, GIF, WebP or BMP image");
        if (header.Pixels <= maxPixels)
        {
            return null;
        }

        var tools = await _tools.Value.WaitAsync(cancellationToken);
        if (tools.Pillow is null && tools.Magick is null)
        {
            throw new ImageResizeException(
                $"Maxwell can't shrink it: {tools.PythonNote}; {tools.MagickNote}. Install Pillow (pip install Pillow) " +
                $"or ImageMagick - or point {PythonVariable} / {MagickVariable} at one");
        }

        var failures = new List<string>();
        foreach (var (tool, name, run) in new (Command?, string, Func<Command, ImageHeader, byte[], long, CancellationToken, Task<byte[]>>)[]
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
                var output = await run(tool, header, data, maxPixels, cancellationToken);
                var result = ImageHeader.Read(output) ?? throw new ImageResizeException("it didn't write an image");
                var (width, height) = (header.Width, header.Height);
                if (width != height && result.Width != result.Height && (width > height) != (result.Width > result.Height))
                {
                    (width, height) = (height, width); // turned upright: report the original as displayed
                }

                return new Resized(output, MediaTypeOf(result.Format), width, height, result.Width, result.Height, name);
            }
            catch (ImageResizeException ex)
            {
                failures.Add($"{name} ({tool}): {ex.Message}");
            }
        }

        throw new ImageResizeException("shrinking it failed - " + string.Join("; ", failures));
    }

    private static string MediaTypeOf(ImageFormat format) => format switch
    {
        ImageFormat.Jpeg => "image/jpeg",
        ImageFormat.Webp => "image/webp",
        ImageFormat.Gif => "image/gif",
        ImageFormat.Bmp => "image/bmp",
        _ => "image/png",
    };

    // ---- Pillow --------------------------------------------------------------------------------

    private const string PillowProbe = "import PIL, PIL.Image, PIL.ImageOps; print('maxwell-pillow', PIL.__version__)";

    /// <summary>argv: pixel limit, input format (PNG, JPEG, GIF, WEBP, BMP). Image on stdin, result on stdout.</summary>
    private const string PillowScript = """
        import io, sys
        from PIL import Image, ImageOps
        limit, fmt = int(sys.argv[1]), sys.argv[2]
        im = Image.open(io.BytesIO(sys.stdin.buffer.read()), formats=[fmt])
        icc = im.info.get("icc_profile")
        im = ImageOps.exif_transpose(im)
        w, h = im.size
        scale = (limit / (w * h)) ** 0.5
        size = (max(1, int(w * scale)), max(1, int(h * scale)))
        out = {"JPEG": "JPEG", "WEBP": "WEBP"}.get(fmt, "PNG")
        if out == "JPEG" and im.mode not in ("RGB", "L"):
            im = im.convert("RGB")
        elif im.mode in ("P", "1"):
            im = im.convert("RGBA")
        im = im.resize(size, Image.LANCZOS)
        options = {"quality": 90} if out in ("JPEG", "WEBP") else {}
        if icc:
            options["icc_profile"] = icc
        buffer = io.BytesIO()
        im.save(buffer, out, **options)
        sys.stdout.buffer.write(buffer.getvalue())
        """;

    private static Task<byte[]> RunPillowAsync(Command python, ImageHeader header, byte[] data, long maxPixels, CancellationToken cancellationToken) =>
        RunToolAsync(python, ["-I", "-c", PillowScript, maxPixels.ToString(System.Globalization.CultureInfo.InvariantCulture), header.Format.ToString().ToUpperInvariant()], data, cancellationToken);

    // ---- ImageMagick ---------------------------------------------------------------------------

    private static Task<byte[]> RunMagickAsync(Command magick, ImageHeader header, byte[] data, long maxPixels, CancellationToken cancellationToken)
    {
        var input = header.Format switch
        {
            ImageFormat.Gif => "gif:-[0]",
            _ => header.Format.ToString().ToLowerInvariant() + ":-",
        };
        var output = header.Format switch
        {
            ImageFormat.Jpeg => "jpeg:-",
            ImageFormat.Webp => "webp:-",
            _ => "png:-",
        };

        // The exact size, computed here: ImageMagick's own area limit (N@) rounds up and can go a few pixels over.
        // Resized as stored, then turned upright (the orientation survives the resize), so the size doesn't
        // depend on the EXIF. +profile drops every profile but the color one.
        var (width, height) = TargetSize(header.Width, header.Height, maxPixels);
        return RunToolAsync(
            magick,
            [input, "-resize", $"{width}x{height}!", "-auto-orient", "+profile", "!icc,*", "-quality", "90", output],
            data,
            cancellationToken);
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
