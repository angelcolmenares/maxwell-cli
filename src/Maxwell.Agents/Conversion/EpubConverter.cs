using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using AngleSharp.Html.Parser;

namespace Maxwell.Agents.Conversion;

/// <summary>
/// EPUB → Markdown: the title and authors, then each chapter in reading order (the spine), converted
/// like HTML. An EPUB is a zip of XHTML pages plus a package file that lists them.
/// </summary>
internal sealed class EpubConverter : IDocumentConverter
{
    private static readonly XNamespace Container = "urn:oasis:names:tc:opendocument:xmlns:container";
    private static readonly XNamespace Opf = "http://www.idpf.org/2007/opf";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";

    public IReadOnlyCollection<string> Extensions { get; } = [".epub"];

    public string Convert(Stream input, ConversionContext context)
    {
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException ex)
        {
            throw new DocumentConversionException($"{context.FileName} isn't a valid EPUB (not a zip file): {ex.Message}", ex);
        }

        using (zip)
        {
            var packagePath = (string?)Xml(zip, "META-INF/container.xml")?.Descendants(Container + "rootfile").FirstOrDefault()?.Attribute("full-path")
                              ?? throw new DocumentConversionException($"{context.FileName} has no META-INF/container.xml; it isn't a valid EPUB");
            var package = Xml(zip, packagePath)
                          ?? throw new DocumentConversionException($"{context.FileName} is missing its package file ({packagePath})");
            var baseDirectory = Path.GetDirectoryName(packagePath)?.Replace('\\', '/') ?? string.Empty;

            var output = new StringBuilder();
            var metadata = package.Root?.Element(Opf + "metadata");
            if (metadata?.Element(Dc + "title")?.Value is { Length: > 0 } title)
            {
                output.Append($"# {title.Trim()}\n\n");
            }

            var authors = metadata?.Elements(Dc + "creator").Select(c => c.Value.Trim()).Where(c => c.Length > 0).ToList() ?? [];
            if (authors.Count > 0)
            {
                output.Append($"**Author{(authors.Count > 1 ? "s" : "")}:** {string.Join(", ", authors)}\n\n");
            }

            var manifest = package.Root?.Element(Opf + "manifest")?.Elements(Opf + "item")
                .Where(i => i.Attribute("id") is not null && i.Attribute("href") is not null)
                .GroupBy(i => (string)i.Attribute("id")!)
                .ToDictionary(g => g.Key, g => (string)g.First().Attribute("href")!) ?? [];

            var parser = new HtmlParser();
            var chapters = 0;
            foreach (var itemRef in package.Root?.Element(Opf + "spine")?.Elements(Opf + "itemref") ?? [])
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if ((string?)itemRef.Attribute("idref") is not { } id || !manifest.TryGetValue(id, out var href))
                {
                    continue;
                }

                var entry = zip.GetEntry(OfficePackage.Resolve(baseDirectory, href.Split('#')[0]));
                if (entry is null)
                {
                    continue;
                }

                using var stream = entry.Open();
                var chapter = HtmlConverter.ToMarkdown(parser.ParseDocument(stream).DocumentElement.OuterHtml).Trim();
                if (chapter.Length > 0)
                {
                    output.Append(chapter).Append("\n\n");
                    chapters++;
                }
            }

            if (chapters == 0)
            {
                throw new DocumentConversionException($"{context.FileName} has no readable chapters");
            }

            return output.ToString();
        }
    }

    private static XDocument? Xml(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path);
        if (entry is null)
        {
            return null;
        }

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
        return XDocument.Load(reader);
    }
}
