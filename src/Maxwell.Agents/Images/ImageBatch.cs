using Maxwell.Agents.Attachments;

namespace Maxwell.Agents.Images;

/// <summary>How big the resized images may be - always keeping their proportions, never enlarging.</summary>
public enum ResizeLimit
{
    /// <summary>The longer side at most N pixels.</summary>
    MaxSide,

    /// <summary>At most N pixels in all (like agents.json "maxImagePixels").</summary>
    MaxPixels,

    /// <summary>At most N pixels wide (as displayed, after the EXIF orientation).</summary>
    Width,

    /// <summary>At most N pixels high (as displayed).</summary>
    Height,
}

/// <summary>What <c>maxwell-cli image resize</c> (and the chat's <c>/resize</c>) was asked to do.</summary>
public sealed record ImageBatchRequest
{
    /// <summary>Image files and folders (their images directly inside, or with <see cref="Recursive"/> all below).</summary>
    public required IReadOnlyList<string> Sources { get; init; }

    public required ResizeLimit Limit { get; init; }

    public required long Size { get; init; }

    /// <summary>Where the new images go; null: "&lt;folder&gt;-resized" next to the folder, when the only source is one.</summary>
    public string? OutputDirectory { get; init; }

    /// <summary>JPEG, PNG or WebP; null keeps each image's format (GIF and BMP that need resizing become PNG).</summary>
    public ImageFormat? Format { get; init; }

    public int Quality { get; init; } = 90;

    public bool Recursive { get; init; }

    /// <summary>Replace files that already exist in the output folder (never a source image itself).</summary>
    public bool Overwrite { get; init; }

    /// <summary>Relative sources and output are from here.</summary>
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;
}

public enum ImageBatchStatus
{
    Resized,
    Converted,
    Copied,
    Skipped,
    Failed,
}

/// <summary>One image's outcome, ready to print: <c>fotos/playa.jpg  4032x3024 → 1600x1200  (3.2 MB → 412 KB)</c>.</summary>
public sealed record ImageBatchItem(string Source, ImageBatchStatus Status, string Detail)
{
    public override string ToString() => $"{Source}  {Detail}";
}

public sealed record ImageBatchResult(string OutputDirectory, int Resized, int Converted, int Copied, int Skipped, int Failed, int Ignored, string? Tools)
{
    public string Summary()
    {
        var parts = new List<string> { $"{Resized} resized" };
        if (Converted > 0)
        {
            parts.Add($"{Converted} converted");
        }

        parts.Add($"{Copied} copied");
        parts.Add($"{Skipped} skipped");
        parts.Add($"{Failed} failed");
        var summary = $"{string.Join(", ", parts)} → {OutputDirectory}";
        if (Ignored > 0)
        {
            summary += $" ({Ignored} other file{(Ignored == 1 ? "" : "s")} ignored)";
        }

        return Tools is null ? summary : $"{summary} - with {Tools}";
    }
}

/// <summary>A mistake in the request itself (exit code 2): no output folder, a missing source...</summary>
public sealed class ImageBatchException(string message) : Exception(message);

/// <summary>
/// Resizes many images into another folder, without the model ever seeing them: <c>maxwell-cli image resize</c>,
/// the chat's <c>/resize</c>, and the <c>resize-images.sh</c> library agents use.
///
/// The originals are never touched: the output folder can't be a source folder, an existing file is
/// replaced only with <see cref="ImageBatchRequest.Overwrite"/>, and never when it's a source image.
/// An image that already fits is copied as it is (or re-encoded, when another format was asked for), so
/// the new folder is complete. Resizing (Pillow, then ImageMagick - see <see cref="ImageResizer"/>) turns
/// photos upright by their EXIF orientation and drops their metadata, except the color profile.
/// </summary>
public static class ImageBatch
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp" };
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private const long MaxFileBytes = 200L * 1024 * 1024;

    private sealed record Plan(string SourcePath, string Display, string RelativeOutput);

    /// <summary>Runs the batch, reporting each image in order as it's done.</summary>
    /// <exception cref="ImageBatchException">The request can't run (nothing was written).</exception>
    public static async Task<ImageBatchResult> RunAsync(ImageBatchRequest request, ImageResizer resizer, Action<ImageBatchItem> report, CancellationToken cancellationToken = default)
    {
        if (request.Size <= 0)
        {
            throw new ImageBatchException("the size must be a positive number of pixels");
        }

        if (request.Quality is < 1 or > 100)
        {
            throw new ImageBatchException("--quality must be from 1 to 100");
        }

        if (request.Format is { } format && format is not (ImageFormat.Jpeg or ImageFormat.Png or ImageFormat.Webp))
        {
            throw new ImageBatchException("--format must be jpg, png or webp");
        }

        if (request.Sources.Count == 0)
        {
            throw new ImageBatchException("give the images or folders to resize");
        }

        var sources = request.Sources.Select(s => Path.GetFullPath(s, request.WorkingDirectory)).ToList();
        foreach (var (source, given) in sources.Zip(request.Sources))
        {
            if (!File.Exists(source) && !Directory.Exists(source))
            {
                throw new ImageBatchException($"not found: {given}");
            }
        }

        var output = OutputFolder(request, sources);
        foreach (var source in sources.Where(Directory.Exists))
        {
            if (PathComparer.Equals(Path.TrimEndingDirectorySeparator(source), output))
            {
                throw new ImageBatchException($"the output folder can't be the folder being resized ({Display(output, request.WorkingDirectory)}): give another with --out");
            }
        }

        // Plan: what each image becomes, before anything is written.
        var (plans, ignored) = Collect(request, sources, output);
        var items = new ImageBatchItem?[plans.Count];
        var work = new List<(int Index, Plan Plan, byte[] Data, ImageHeader Header, int Width, int Height, ImageFormat Output, string Target)>();
        var copies = new List<(int Index, Plan Plan, string Target, ImageHeader Header, long Bytes)>();
        var targets = new Dictionary<string, string>(PathComparer);
        var sourceSet = new HashSet<string>(plans.Select(p => p.SourcePath), PathComparer);

        for (var i = 0; i < plans.Count; i++)
        {
            var plan = plans[i];
            var info = new FileInfo(plan.SourcePath);
            if (info.Length > MaxFileBytes)
            {
                items[i] = new(plan.Display, ImageBatchStatus.Skipped, $"skipped: {AttachmentLoader.FormatBytes(info.Length)}, over the {AttachmentLoader.FormatBytes(MaxFileBytes)} limit");
                continue;
            }

            var data = await File.ReadAllBytesAsync(plan.SourcePath, cancellationToken);
            if (ImageHeader.Read(data) is not { } header)
            {
                items[i] = new(plan.Display, ImageBatchStatus.Skipped, "skipped: not a PNG, JPEG, GIF, WebP or BMP image");
                continue;
            }

            var scale = Scale(header, request.Limit, request.Size);
            var fits = scale >= 1;
            var outputFormat = request.Format ?? (fits ? header.Format : ImageResizer.DefaultOutput(header.Format));
            var relative = outputFormat == header.Format ? plan.RelativeOutput : Path.ChangeExtension(plan.RelativeOutput, Extension(outputFormat));
            var target = Path.GetFullPath(Path.Combine(output, relative));

            if (!targets.TryAdd(target, plan.Display))
            {
                items[i] = new(plan.Display, ImageBatchStatus.Failed, $"failed: {targets[target]} also becomes {Display(target, request.WorkingDirectory)}");
                continue;
            }

            if (sourceSet.Contains(target))
            {
                items[i] = new(plan.Display, ImageBatchStatus.Skipped, $"skipped: it would replace the source image {Display(target, request.WorkingDirectory)}");
                continue;
            }

            if (File.Exists(target) && !request.Overwrite)
            {
                items[i] = new(plan.Display, ImageBatchStatus.Skipped, $"skipped: {Display(target, request.WorkingDirectory)} already exists (--overwrite replaces it)");
                continue;
            }

            if (fits && outputFormat == header.Format)
            {
                copies.Add((i, plan, target, header, info.Length));
                continue;
            }

            var (width, height) = fits ? (header.Width, header.Height)
                : request.Limit == ResizeLimit.MaxPixels ? ImageResizer.TargetSize(header.Width, header.Height, request.Size)
                : (Math.Max(1, (int)Math.Floor(header.Width * scale)), Math.Max(1, (int)Math.Floor(header.Height * scale)));
            work.Add((i, plan, data, header, width, height, outputFormat, target));
        }

        // No tool to resize with: say so once, before writing anything.
        string? toolsUsed = null;
        if (work.Count > 0 && await resizer.MissingToolsAsync(cancellationToken) is { } missing)
        {
            throw new ImageBatchException($"{work.Count} image{(work.Count == 1 ? "" : "s")} need resizing, but {missing}");
        }

        // Report in order, as soon as every earlier image is done.
        var next = 0;
        var gate = new object();
        void Flush()
        {
            lock (gate)
            {
                while (next < items.Length && items[next] is { } ready)
                {
                    report(ready);
                    next++;
                }
            }
        }

        void Done(int index, ImageBatchItem item)
        {
            lock (gate)
            {
                items[index] = item;
            }

            Flush();
        }

        Flush(); // what was already decided while planning (skipped, failed)
        foreach (var copy in copies)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(copy.Target)!);
            File.Copy(copy.Plan.SourcePath, copy.Target, overwrite: true);
            Done(copy.Index, new(copy.Plan.Display, ImageBatchStatus.Copied, $"{copy.Header.UprightWidth}x{copy.Header.UprightHeight}  (copied: already fits)"));
        }

        var tools = new HashSet<string>();
        await Parallel.ForEachAsync(
            work,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4), CancellationToken = cancellationToken },
            async (job, token) =>
            {
                try
                {
                    var resized = await resizer.ResizeAsync(job.Data, job.Header, job.Width, job.Height, job.Output, request.Quality, token);
                    Directory.CreateDirectory(Path.GetDirectoryName(job.Target)!);
                    await File.WriteAllBytesAsync(job.Target, resized.Data, token);
                    lock (tools)
                    {
                        tools.Add(resized.Tool);
                    }

                    var converted = job.Output != job.Header.Format ? $", {Name(job.Header.Format)} → {Name(job.Output)}" : string.Empty;
                    var status = job.Width == job.Header.Width && job.Height == job.Header.Height ? ImageBatchStatus.Converted : ImageBatchStatus.Resized;
                    var size = status == ImageBatchStatus.Converted
                        ? $"{resized.Width}x{resized.Height}"
                        : $"{resized.OriginalWidth}x{resized.OriginalHeight} → {resized.Width}x{resized.Height}";
                    Done(job.Index, new(job.Plan.Display, status,
                        $"{size}  ({AttachmentLoader.FormatBytes(job.Data.LongLength)} → {AttachmentLoader.FormatBytes(resized.Data.LongLength)}{converted})"));
                }
                catch (ImageResizeException ex)
                {
                    Done(job.Index, new(job.Plan.Display, ImageBatchStatus.Failed, "failed: " + ex.Message));
                }
            });

        if (tools.Count > 0)
        {
            toolsUsed = string.Join(" and ", tools.Order());
        }

        var all = items.Select(i => i!).ToList();
        return new ImageBatchResult(
            Display(output, request.WorkingDirectory) + Path.DirectorySeparatorChar,
            all.Count(i => i.Status == ImageBatchStatus.Resized),
            all.Count(i => i.Status == ImageBatchStatus.Converted),
            all.Count(i => i.Status == ImageBatchStatus.Copied),
            all.Count(i => i.Status == ImageBatchStatus.Skipped),
            all.Count(i => i.Status == ImageBatchStatus.Failed),
            ignored,
            toolsUsed);
    }

    private static string OutputFolder(ImageBatchRequest request, List<string> sources)
    {
        if (request.OutputDirectory is { Length: > 0 } given)
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(given, request.WorkingDirectory));
        }

        if (sources is [var only] && Directory.Exists(only))
        {
            var folder = Path.TrimEndingDirectorySeparator(only);
            if (Path.GetDirectoryName(folder) is null)
            {
                throw new ImageBatchException("give --out: there's no folder next to a drive's root");
            }

            return folder + "-resized";
        }

        throw new ImageBatchException("give --out: the default (\"<folder>-resized\", next to it) is only for a single folder");
    }

    private static (List<Plan> Plans, int Ignored) Collect(ImageBatchRequest request, List<string> sources, string output)
    {
        var plans = new List<Plan>();
        var seen = new HashSet<string>(PathComparer);
        var ignored = 0;
        foreach (var source in sources)
        {
            if (File.Exists(source))
            {
                if (seen.Add(source))
                {
                    plans.Add(new Plan(source, Display(source, request.WorkingDirectory), Path.GetFileName(source)));
                }

                continue;
            }

            var folder = Path.TrimEndingDirectorySeparator(source);
            var files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions
            {
                RecurseSubdirectories = request.Recursive,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
            });
            foreach (var file in files.Order(PathComparer))
            {
                // The output folder may be inside a folder resized with --recursive: don't resize the results.
                if (IsInside(file, output))
                {
                    continue;
                }

                if (!ImageExtensions.Contains(Path.GetExtension(file)))
                {
                    ignored++;
                    continue;
                }

                if (seen.Add(file))
                {
                    plans.Add(new Plan(file, Display(file, request.WorkingDirectory), Path.GetRelativePath(folder, file)));
                }
            }
        }

        return (plans, ignored);
    }

    /// <summary>How much smaller the image must get (≥ 1: it already fits).</summary>
    internal static double Scale(ImageHeader header, ResizeLimit limit, long size) => limit switch
    {
        ResizeLimit.MaxSide => (double)size / Math.Max(header.Width, header.Height),
        ResizeLimit.MaxPixels => Math.Sqrt((double)size / header.Pixels),
        ResizeLimit.Width => (double)size / header.UprightWidth,
        _ => (double)size / header.UprightHeight,
    };

    private static bool IsInside(string path, string folder) =>
        path.StartsWith(folder + Path.DirectorySeparatorChar, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Extension(ImageFormat format) => format switch
    {
        ImageFormat.Jpeg => ".jpg",
        ImageFormat.Webp => ".webp",
        _ => ".png",
    };

    private static string Name(ImageFormat format) => format.ToString().ToUpperInvariant();

    private static string Display(string path, string workingDirectory)
    {
        var relative = Path.GetRelativePath(workingDirectory, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative;
    }
}
