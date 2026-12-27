using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Maxwell.Agents.Attachments;
using Maxwell.Agents.Batches;
using Maxwell.Conversion;

namespace Maxwell.Agents.Documents;

/// <summary>What <c>maxwell-cli convert</c> (and the chat's <c>/convert</c>) was asked to do.</summary>
public sealed record DocumentBatchRequest
{
    /// <summary>Documents and folders of them (directly inside, or with <see cref="Recursive"/> all below).</summary>
    public required IReadOnlyList<string> Sources { get; init; }

    /// <summary>
    /// Where the Markdown goes; null: "&lt;folder&gt;-md" next to the folder when the only source is one,
    /// and next to each document when only files are given.
    /// </summary>
    public string? OutputDirectory { get; init; }

    public bool Recursive { get; init; }

    /// <summary>Convert again even what's up to date (a .md newer than its document).</summary>
    public bool Overwrite { get; init; }

    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;
}

public enum DocumentBatchStatus
{
    Converted,
    UpToDate,
    Skipped,
    Failed,
}

/// <summary>One document's outcome: <c>docs/informe.pdf  → docs-md/informe.pdf.md  (12 pages, 48,210 chars, 1.2s)</c>.</summary>
public sealed record DocumentBatchItem(string Source, DocumentBatchStatus Status, string Detail, bool Decrypted = false)
{
    public override string ToString() => $"{Source}  {Detail}";
}

public sealed record DocumentBatchResult(string Output, int Converted, int UpToDate, int Skipped, int Failed, int Ignored, int Decrypted)
{
    public string Summary()
    {
        var summary = $"{Converted} converted, {UpToDate} up to date, {Skipped} skipped, {Failed} failed → {Output}";
        if (Ignored > 0)
        {
            summary += $" ({Ignored} other file{(Ignored == 1 ? "" : "s")} ignored)";
        }

        if (Decrypted > 0)
        {
            summary += $"; {Decrypted} opened with a password - {(Decrypted == 1 ? "its Markdown isn't" : "their Markdown isn't")} protected";
        }

        return summary;
    }
}

/// <summary>
/// Converts many documents to Markdown files, with the converters @attachments use - in full, though:
/// every row of a big sheet. <c>maxwell-cli convert</c>, the chat's <c>/convert</c>, and the
/// <c>convert-docs.sh</c> library agents use.
///
/// <c>informe.pdf</c> becomes <c>informe.pdf.md</c> (the original's extension kept: two documents never
/// clash, and the format stays visible) in "&lt;folder&gt;-md" next to a single folder, next to each
/// document when files are given, or in <c>--out</c>. A .md newer than its document is up to date and
/// left alone, so running it again converts only what changed; <c>--overwrite</c> converts everything.
/// The documents themselves are never touched.
/// </summary>
public static class DocumentBatch
{
    private const string Suffix = ".md";
    private static readonly Regex Pages = new(@"^<!-- Page \d+ -->", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex Slides = new(@"^<!-- Slide number: \d+ -->", RegexOptions.Multiline | RegexOptions.Compiled);

    /// <exception cref="FileBatchException">The request can't run (nothing was written).</exception>
    public static async Task<DocumentBatchResult> RunAsync(
        DocumentBatchRequest request,
        DocumentConverters converters,
        IPasswordPrompt? passwordPrompt,
        Action<DocumentBatchItem> report,
        CancellationToken cancellationToken = default)
    {
        var paths = FileBatch.Resolve(request.Sources, request.WorkingDirectory, "give the documents or folders to convert");
        var output = FileBatch.OutputFolder(request.OutputDirectory, paths, request.WorkingDirectory, "-md", filesMayStay: true);
        FileBatch.CheckNotASource(output, paths, request.WorkingDirectory, "converted");

        var (sources, ignored) = FileBatch.Collect(paths, request.Recursive, request.WorkingDirectory, file => AttachmentLoader.IsConvertible(Path.GetExtension(file), converters), output);
        var results = new FileBatch.OrderedReport<DocumentBatchItem>(sources.Count, report);
        var targets = new Dictionary<string, string>(FileBatch.PathComparer);
        var work = new List<(int Index, FileBatch.Source Source, string Target)>();

        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            if (!AttachmentLoader.IsConvertible(Path.GetExtension(source.FullPath), converters))
            {
                results.Set(i, new(source.Display, DocumentBatchStatus.Skipped,
                    "skipped: not a document Maxwell converts (PDF, Word, PowerPoint, Excel, HTML, EPUB, notebooks, zip; .msg and audio with markitdown)"));
                continue;
            }

            var target = output is null ? source.FullPath + Suffix : Path.GetFullPath(Path.Combine(output, source.RelativeOutput + Suffix));
            if (!targets.TryAdd(target, source.Display))
            {
                results.Set(i, new(source.Display, DocumentBatchStatus.Failed, $"failed: {targets[target]} also becomes {FileBatch.Display(target, request.WorkingDirectory)}"));
                continue;
            }

            if (!request.Overwrite && File.Exists(target) && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(source.FullPath))
            {
                results.Set(i, new(source.Display, DocumentBatchStatus.UpToDate, "up to date"));
                continue;
            }

            work.Add((i, source, target));
        }

        results.Flush();

        var loader = new AttachmentLoader(
            new AttachmentOptions { Converters = converters, Complete = true, MaxTextChars = int.MaxValue, MaxFileBytes = 200L * 1024 * 1024 },
            passwordPrompt);

        // Several at a time - one at a time when the chat may ask for a password, so prompts don't mix with output.
        await Parallel.ForEachAsync(
            work,
            new ParallelOptions { MaxDegreeOfParallelism = passwordPrompt is null ? Math.Clamp(Environment.ProcessorCount, 1, 4) : 1, CancellationToken = cancellationToken },
            async (job, token) =>
            {
                var clock = Stopwatch.StartNew();
                var loaded = await loader.LoadAsync(new AttachmentReference(job.Source.Display, job.Source.FullPath, job.Source.Display), token);
                if (loaded.Kind != AttachmentKind.Converted || loaded.Text is null)
                {
                    results.Done(job.Index, new(job.Source.Display, DocumentBatchStatus.Failed, "failed: " + (loaded.Error ?? "no text")));
                    return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(job.Target)!);
                await File.WriteAllTextAsync(job.Target, loaded.Text.ReplaceLineEndings("\n"), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), token);

                var details = new List<string>();
                foreach (var (pattern, unit) in new[] { (Pages, "page"), (Slides, "slide") })
                {
                    var count = pattern.Matches(loaded.Text).Count;
                    if (count > 0)
                    {
                        details.Add($"{count} {unit}{(count == 1 ? "" : "s")}");
                    }
                }

                details.Add($"{loaded.Text.Length:N0} chars");
                if (loaded.Converter is { } converter && converter != LoadedAttachment.BuiltInConverter)
                {
                    details.Add("via " + converter);
                }

                details.Add($"{clock.Elapsed.TotalSeconds:0.0}s");
                var detail = $"→ {FileBatch.Display(job.Target, request.WorkingDirectory)}  ({string.Join(", ", details)})";
                if (loaded.Decrypted)
                {
                    detail += "  - opened with its password: this Markdown isn't protected";
                }

                results.Done(job.Index, new(job.Source.Display, DocumentBatchStatus.Converted, detail, loaded.Decrypted));
            });

        var items = results.Items.ToList();
        return new DocumentBatchResult(
            output is null ? "next to each document" : FileBatch.Display(output, request.WorkingDirectory) + Path.DirectorySeparatorChar,
            items.Count(i => i.Status == DocumentBatchStatus.Converted),
            items.Count(i => i.Status == DocumentBatchStatus.UpToDate),
            items.Count(i => i.Status == DocumentBatchStatus.Skipped),
            items.Count(i => i.Status == DocumentBatchStatus.Failed),
            ignored,
            items.Count(i => i.Decrypted));
    }
}
