using System.ComponentModel;
using System.Text;
using Maxwell.Agents.Attachments;
using Maxwell.Conversion;

namespace Maxwell.Agents.Tools;

/// <summary>
/// "read" - lets the model examine a file's contents before deciding how (or
/// whether) to edit it. Lines are numbered so the model can refer back to
/// specific locations, mirroring how most coding-agent "read" tools behave; the
/// numbering is display-only and is never mistaken for file content by
/// <see cref="EditFileTool"/>, which always matches against the raw file text.
///
/// Documents with a built-in converter (Word, PowerPoint, Excel, HTML, EPUB, notebooks, zip) are read
/// as their Markdown conversion - complete, unlike an @file attachment, which samples big sheets - so the
/// model can page through a document the same way. Other binary files get an error, not garbage.
/// </summary>
public sealed class ReadFileTool(string rootDirectory, DocumentConverters? converters = null)
{
    private readonly DocumentConverters _converters = converters ?? DocumentConverters.Default;

    private const int MaxLines = 2000;
    private const int HeadTailLines = 500;

    [Description(
        "Read a text file's contents so you can inspect it before editing. Returns the file " +
        "with 1-based line numbers prefixed (the prefix is for your reference only and is not " +
        "part of the file's actual content). Large files are truncated; pass startLine/endLine " +
        "to page through them. Documents (.docx, .pptx, .xlsx, .xls, .html, .epub, .ipynb, .zip) " +
        "are returned converted to Markdown, complete (every sheet row, with a summary of the " +
        "formulas), and can be paged the same way.")]
    public async Task<string> Read(
        [Description("Path to the file, absolute or relative to the project's working directory.")]
        string path,
        [Description("1-based line number to start at (inclusive). Omit to start at line 1.")]
        int? startLine = null,
        [Description("1-based line number to stop at (inclusive). Omit to read to the end of the file.")]
        int? endLine = null,
        CancellationToken cancellationToken = default)
    {
        string fullPath;
        try
        {
            fullPath = ToolPaths.Resolve(rootDirectory, path);
        }
        catch (Exception ex)
        {
            return $"Error: invalid path '{path}' ({ex.Message}).";
        }

        if (!File.Exists(fullPath))
        {
            return $"Error: file not found: {ToolPaths.Display(rootDirectory, fullPath)}";
        }

        string[] lines;
        string? convertedFrom = null;
        try
        {
            var extension = Path.GetExtension(fullPath);
            if (_converters.TryGet(extension, out _))
            {
                // A protected PDF opens with a password typed for it earlier in this chat, or MAXWELL_PDF_PASSWORD;
                // the tool never takes one (it would pass through the model and into the session).
                var markdown = await DocumentPasswords.ConvertAsync(
                    _converters, fullPath, ToolPaths.Display(rootDirectory, fullPath), prompt: null, cancellationToken, complete: true);
                lines = markdown.TrimEnd('\n').Split('\n');
                convertedFrom = extension.TrimStart('.').ToUpperInvariant();
            }
            else if (IsBinary(fullPath))
            {
                return $"Error: {ToolPaths.Display(rootDirectory, fullPath)} is a binary file ({new FileInfo(fullPath).Length} bytes) " +
                       "that read can't show as text. Use another tool (e.g. bash with a suitable program) to inspect it.";
            }
            else
            {
                lines = await File.ReadAllLinesAsync(fullPath, cancellationToken);
            }
        }
        catch (DocumentConversionException ex)
        {
            return $"Error: {ex.Message}";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"Error: could not read '{path}': {ex.Message}";
        }

        if (lines.Length == 0)
        {
            return $"{ToolPaths.Display(rootDirectory, fullPath)} is empty.";
        }

        var from = Math.Max(1, startLine ?? 1);
        var to = Math.Min(lines.Length, endLine ?? lines.Length);
        if (from > to)
        {
            return $"Error: startLine ({from}) is after endLine ({to}); file has {lines.Length} lines.";
        }

        var explicitRange = startLine is not null || endLine is not null;
        var builder = new StringBuilder();
        builder.AppendLine(convertedFrom is null
            ? $"{ToolPaths.Display(rootDirectory, fullPath)} ({lines.Length} lines):"
            : $"{ToolPaths.Display(rootDirectory, fullPath)} ({convertedFrom} converted to Markdown, {lines.Length} lines):");

        if (!explicitRange && to - from + 1 > MaxLines)
        {
            AppendLines(builder, lines, from, from + HeadTailLines - 1);
            builder.AppendLine($"... [{to - from + 1 - 2 * HeadTailLines} lines omitted; pass startLine/endLine to page through the rest] ...");
            AppendLines(builder, lines, to - HeadTailLines + 1, to);
        }
        else
        {
            AppendLines(builder, lines, from, to);
        }

        return builder.ToString();
    }

    /// <summary>A NUL byte in the first 8 KB means binary - unless it's UTF-16 text, which has NULs and a BOM.</summary>
    internal static bool IsBinary(string path)
    {
        Span<byte> head = stackalloc byte[8192];
        int read;
        using (var stream = File.OpenRead(path))
        {
            read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        }

        head = head[..read];
        if (head.StartsWith(new byte[] { 0xFF, 0xFE }) || head.StartsWith(new byte[] { 0xFE, 0xFF }))
        {
            return false;
        }

        return head.IndexOf((byte)0) >= 0;
    }

    private static void AppendLines(StringBuilder builder, IReadOnlyList<string> lines, int from, int to)
    {
        for (var i = from; i <= to; i++)
        {
            builder.Append(i).Append('\t').AppendLine(lines[i - 1]);
        }
    }
}
