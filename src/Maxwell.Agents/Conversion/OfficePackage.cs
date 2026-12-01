using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace Maxwell.Agents.Conversion;

/// <summary>
/// Reads the parts of an Office Open XML file (docx, pptx: a zip of XML parts linked by relationships).
/// Only what text extraction needs: parts by path, and relationship targets.
/// </summary>
internal sealed class OfficePackage : IDisposable
{
    public static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";

    private readonly ZipArchive _zip;

    public OfficePackage(Stream stream, string fileName)
    {
        try
        {
            _zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException ex)
        {
            throw new DocumentConversionException($"{fileName} isn't a valid Office file (not a zip package): {ex.Message}", ex);
        }

        FileName = fileName;
    }

    public string FileName { get; }

    /// <summary>The part at <paramref name="path"/> ("word/document.xml"), or null if the package doesn't have it.</summary>
    public XDocument? Part(string path)
    {
        var entry = _zip.GetEntry(path.TrimStart('/'));
        if (entry is null)
        {
            return null;
        }

        using var stream = entry.Open();

        // No DTDs, no external entities: a document is data, never instructions to fetch something.
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader);
    }

    /// <summary>A part's raw stream (for streaming big parts with an XmlReader), or null if missing.</summary>
    public Stream? Open(string path) => _zip.GetEntry(path.TrimStart('/'))?.Open();

    public XDocument RequiredPart(string path) =>
        Part(path) ?? throw new DocumentConversionException($"{FileName} has no {path}; it may be damaged or not a real {Path.GetExtension(FileName)} file");

    /// <summary>
    /// The relationships of <paramref name="partPath"/>: id → (target, external). Internal targets are
    /// resolved to package paths ("ppt/slides/slide1.xml").
    /// </summary>
    public Dictionary<string, (string Target, bool External)> RelationshipsOf(string partPath)
    {
        var directory = Path.GetDirectoryName(partPath)?.Replace('\\', '/') ?? string.Empty;
        var relsPath = $"{(directory.Length > 0 ? directory + "/" : "")}_rels/{Path.GetFileName(partPath)}.rels";
        var result = new Dictionary<string, (string, bool)>(StringComparer.Ordinal);
        if (Part(relsPath) is not { } rels)
        {
            return result;
        }

        foreach (var rel in rels.Root!.Elements(PackageRelationships + "Relationship"))
        {
            var id = (string?)rel.Attribute("Id");
            var target = (string?)rel.Attribute("Target");
            if (id is null || target is null)
            {
                continue;
            }

            var external = string.Equals((string?)rel.Attribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase);
            result[id] = (external ? target : Resolve(directory, target), external);
        }

        return result;
    }

    /// <summary>"ppt/slides" + "../notesSlides/notesSlide1.xml" → "ppt/notesSlides/notesSlide1.xml".</summary>
    internal static string Resolve(string directory, string target)
    {
        if (target.StartsWith('/'))
        {
            return target.TrimStart('/');
        }

        var parts = new List<string>(directory.Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var segment in Uri.UnescapeDataString(target).Split('/'))
        {
            if (segment == "..")
            {
                if (parts.Count > 0)
                {
                    parts.RemoveAt(parts.Count - 1);
                }
            }
            else if (segment is not ("." or ""))
            {
                parts.Add(segment);
            }
        }

        return string.Join('/', parts);
    }

    public void Dispose() => _zip.Dispose();
}
