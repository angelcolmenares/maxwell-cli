using System.IO.Compression;
using System.Text;
using Maxwell.Agents.Attachments;

namespace Maxwell.Agents.Conversion;

/// <summary>
/// Zip archive → Markdown: a <c>## File: path</c> section per file, converted with the other built-in
/// converters (a .docx inside becomes Markdown), text files as they are, other binaries noted by size.
/// Limits keep a hostile or huge archive (a zip bomb) from exhausting memory: files, bytes and nesting.
/// </summary>
internal sealed class ZipConverter : IDocumentConverter
{
    internal const int MaxEntries = 100;
    internal const long MaxEntryBytes = 20 * 1024 * 1024;
    internal const long MaxTotalBytes = 50 * 1024 * 1024;
    internal const int MaxDepth = 3;

    public IReadOnlyCollection<string> Extensions { get; } = [".zip"];

    public string Convert(Stream input, ConversionContext context)
    {
        if (context.Depth >= MaxDepth)
        {
            return $"(archive nested too deep; not opened)\n";
        }

        ZipArchive zip;
        try
        {
            zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException ex)
        {
            throw new DocumentConversionException($"{context.FileName} isn't a valid zip file: {ex.Message}", ex);
        }

        using (zip)
        {
            var output = new StringBuilder();
            var files = zip.Entries
                .Where(e => !e.FullName.EndsWith('/') && !e.FullName.StartsWith("__MACOSX/", StringComparison.Ordinal))
                .OrderBy(e => e.FullName, StringComparer.Ordinal)
                .ToList();
            output.Append($"Archive {context.FileName}: {files.Count} file{(files.Count == 1 ? "" : "s")}\n\n");

            long total = 0;
            foreach (var entry in files.Take(MaxEntries))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                output.Append($"## File: {entry.FullName}\n\n");

                if (entry.Length > MaxEntryBytes || total + entry.Length > MaxTotalBytes)
                {
                    output.Append($"({AttachmentLoader.FormatBytes(entry.Length)}, too big to include)\n\n");
                    continue;
                }

                byte[] bytes;
                try
                {
                    bytes = Read(entry, MaxEntryBytes);
                }
                catch (InvalidDataException ex)
                {
                    output.Append($"(could not be extracted: {ex.Message})\n\n");
                    continue;
                }

                total += bytes.Length;
                output.Append(Describe(entry.FullName, bytes, context)).Append("\n\n");
            }

            if (files.Count > MaxEntries)
            {
                output.Append($"[{files.Count - MaxEntries} more files not shown]\n");
            }

            return output.ToString();
        }
    }

    private static string Describe(string name, byte[] bytes, ConversionContext context)
    {
        var extension = Path.GetExtension(name);
        if (context.Converters.TryGet(extension, out var converter))
        {
            try
            {
                using var stream = new MemoryStream(bytes, writable: false);
                return DocumentConverters.Run(converter, stream, context.For(name)).Trim();
            }
            catch (DocumentConversionException ex)
            {
                return $"(could not be converted: {ex.Message})";
            }
        }

        if (AttachmentLoader.TryDecodeText(bytes, out var text))
        {
            return text.TrimEnd();
        }

        return $"(binary file, {AttachmentLoader.FormatBytes(bytes.Length)}, not converted)";
    }

    /// <summary>Reads an entry, refusing to go past <paramref name="limit"/> whatever its header claims.</summary>
    private static byte[] Read(ZipArchiveEntry entry, long limit)
    {
        using var source = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = source.Read(chunk)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                throw new InvalidDataException($"it expands past {AttachmentLoader.FormatBytes(limit)}");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
