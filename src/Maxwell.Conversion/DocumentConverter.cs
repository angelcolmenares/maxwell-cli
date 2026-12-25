using System.Text;

namespace Maxwell.Conversion;

/// <summary>
/// Turns one document format into Markdown for the model, in-process (no Python, no external tool).
/// Converters only read; they never run anything embedded in a document.
/// </summary>
public interface IDocumentConverter
{
    /// <summary>File extensions handled, with the dot (".docx").</summary>
    IReadOnlyCollection<string> Extensions { get; }

    /// <summary>
    /// Converts <paramref name="input"/> (seekable, positioned at the start) to Markdown.
    /// Throws <see cref="DocumentConversionException"/> for files it can't read.
    /// </summary>
    string Convert(Stream input, ConversionContext context);
}

/// <summary>A document couldn't be converted; the message says why, for the user and the model.</summary>
public class DocumentConversionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The document needs a password to open (a PDF with an open password): none was given, or the one
/// given is wrong (<see cref="PasswordGiven"/>). A PDF with only a permissions password opens without one.
/// </summary>
public sealed class DocumentPasswordException(string message, bool passwordGiven, Exception? inner = null) : DocumentConversionException(message, inner)
{
    public bool PasswordGiven { get; } = passwordGiven;
}

/// <summary>What a converter may need beyond the bytes: the file's name, cancellation, and the other converters (for archives).</summary>
public sealed class ConversionContext
{
    public required string FileName { get; init; }
    public required DocumentConverters Converters { get; init; }
    public CancellationToken CancellationToken { get; init; }

    /// <summary>How many archives deep this file is (a zip inside a zip is 2).</summary>
    public int Depth { get; init; }

    /// <summary>
    /// False (an @file attachment): big content may be sampled - a long sheet shows its first and last
    /// rows - so one file doesn't fill the context. True (the <c>read</c> tool): everything.
    /// </summary>
    public bool Complete { get; init; }

    /// <summary>The password to open this file with (a protected PDF); not passed on to files inside archives.</summary>
    public string? Password { get; init; }

    public ConversionContext For(string fileName) => new()
    {
        FileName = fileName,
        Converters = Converters,
        CancellationToken = CancellationToken,
        Depth = Depth + 1,
        Complete = Complete,
    };
}

/// <summary>The built-in converters, by extension.</summary>
public sealed class DocumentConverters
{
    private readonly Dictionary<string, IDocumentConverter> _byExtension = new(StringComparer.OrdinalIgnoreCase);

    public DocumentConverters(IEnumerable<IDocumentConverter> converters)
    {
        foreach (var converter in converters)
        {
            foreach (var extension in converter.Extensions)
            {
                _byExtension[extension] = converter;
            }
        }
    }

    private DocumentConverters(Dictionary<string, IDocumentConverter> byExtension, ConversionCache? cache)
    {
        _byExtension = byExtension;
        Cache = cache;
    }

    /// <summary>Where conversions are kept between uses, if anywhere.</summary>
    public ConversionCache? Cache { get; }

    /// <summary>The same converters, keeping their results in <paramref name="cache"/>.</summary>
    public DocumentConverters WithCache(ConversionCache? cache) => new(_byExtension, cache);

    /// <summary>Word, PowerPoint, Excel (also .xls), PDF, HTML, EPUB, Jupyter notebooks and zip archives.</summary>
    public static DocumentConverters Default { get; } = new(
    [
        new DocxConverter(),
        new PptxConverter(),
        new SpreadsheetConverter(),
        new PdfConverter(),
        new HtmlConverter(),
        new EpubConverter(),
        new NotebookConverter(),
        new ZipConverter(),
    ]);

    public IReadOnlyCollection<string> Extensions => _byExtension.Keys;

    public bool TryGet(string extension, out IDocumentConverter converter) =>
        _byExtension.TryGetValue(extension, out converter!);

    /// <summary>Converts a file on disk. Runs on the thread pool; checks <paramref name="cancellationToken"/> as it goes.</summary>
    /// <param name="complete">See <see cref="ConversionContext.Complete"/>.</param>
    /// <param name="password">
    /// Opens a protected PDF. Such a conversion never goes through <see cref="Cache"/>: the text of a
    /// protected document isn't left on disk in the clear.
    /// </param>
    public Task<string> ConvertFileAsync(string path, CancellationToken cancellationToken = default, bool complete = false, string? password = null)
    {
        if (!TryGet(Path.GetExtension(path), out var converter))
        {
            throw new DocumentConversionException($"no built-in converter for '{Path.GetExtension(path)}' files");
        }

        return Cache is null || password is not null
            ? ConvertUncachedAsync(converter, path, complete, cancellationToken, password)
            : Cache.GetOrAddAsync(
                path,
                $"maxwell:{ConversionCache.BuiltInVersion}:{(complete ? "complete" : "sampled")}",
                () => ConvertUncachedAsync(converter, path, complete, cancellationToken),
                cancellationToken);
    }

    private Task<string> ConvertUncachedAsync(IDocumentConverter converter, string path, bool complete, CancellationToken cancellationToken, string? password = null)
    {
        return Task.Run(() =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, FileOptions.SequentialScan);
            return Run(converter, stream, new ConversionContext
            {
                FileName = Path.GetFileName(path),
                Converters = this,
                CancellationToken = cancellationToken,
                Complete = complete,
                Password = password,
            });
        }, cancellationToken);
    }

    /// <summary>Runs a converter, turning library exceptions about malformed files into <see cref="DocumentConversionException"/>.</summary>
    internal static string Run(IDocumentConverter converter, Stream input, ConversionContext context)
    {
        try
        {
            return MarkdownText.Tidy(converter.Convert(input, context));
        }
        catch (Exception ex) when (ex is not (DocumentConversionException or OperationCanceledException))
        {
            throw new DocumentConversionException($"couldn't read {context.FileName}: {ex.Message}", ex);
        }
    }
}

/// <summary>Small helpers for writing Markdown.</summary>
internal static class MarkdownText
{
    /// <summary>A pipe table; the first row is the header. Ragged rows are padded.</summary>
    public static string Table(IReadOnlyList<IReadOnlyList<string>> rows)
    {
        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var columns = rows.Max(r => r.Count);
        if (columns == 0)
        {
            return string.Empty;
        }

        var text = new StringBuilder();
        void Row(IReadOnlyList<string> cells)
        {
            text.Append('|');
            for (var c = 0; c < columns; c++)
            {
                text.Append(' ').Append(c < cells.Count ? Cell(cells[c]) : string.Empty).Append(" |");
            }

            text.Append('\n');
        }

        Row(rows[0]);
        text.Append('|').Append(string.Concat(Enumerable.Repeat(" --- |", columns))).Append('\n');
        foreach (var row in rows.Skip(1))
        {
            Row(row);
        }

        return text.ToString();
    }

    /// <summary>Cell text on one line, with pipes escaped.</summary>
    public static string Cell(string text) =>
        string.Join("<br>", text.Trim().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Replace("|", "\\|", StringComparison.Ordinal);

    /// <summary>Normalizes line endings, trims trailing spaces and collapses runs of blank lines.</summary>
    public static string Tidy(string markdown)
    {
        var text = new StringBuilder(markdown.Length);
        var blank = 0;
        var inFence = false;
        foreach (var raw in markdown.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
            }

            if (line.Length == 0 && !inFence)
            {
                if (++blank > 1 || text.Length == 0)
                {
                    continue;
                }
            }
            else
            {
                blank = 0;
            }

            text.Append(line).Append('\n');
        }

        return text.ToString().TrimEnd() + "\n";
    }

    /// <summary>Wraps <paramref name="text"/> in a marker (** or *), keeping surrounding whitespace outside it.</summary>
    public static string Emphasize(string text, string marker)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return text;
        }

        var start = text.IndexOf(trimmed[0]);
        return text[..start] + marker + trimmed + marker + text[(start + trimmed.Length)..];
    }
}
