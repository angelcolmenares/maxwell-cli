using System.Text;
using System.Xml.Linq;

namespace Maxwell.Agents.Conversion;

/// <summary>
/// PowerPoint (.pptx) → Markdown, slide by slide in presentation order: a <c>&lt;!-- Slide number: N --&gt;</c>
/// marker (as Python's markitdown writes it), the title as a heading, text boxes, tables, picture
/// descriptions, then the speaker notes.
/// </summary>
internal sealed class PptxConverter : IDocumentConverter
{
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";

    public IReadOnlyCollection<string> Extensions { get; } = [".pptx", ".pptm", ".ppsx"];

    public string Convert(Stream input, ConversionContext context)
    {
        using var package = new OfficePackage(input, context.FileName);
        const string presentationPart = "ppt/presentation.xml";
        var presentation = package.RequiredPart(presentationPart);
        var relationships = package.RelationshipsOf(presentationPart);

        var output = new StringBuilder();
        var number = 0;
        foreach (var slideId in presentation.Root?.Element(P + "sldIdLst")?.Elements(P + "sldId") ?? [])
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if ((string?)slideId.Attribute(OfficePackage.Relationships + "id") is not { } id
                || !relationships.TryGetValue(id, out var target)
                || package.Part(target.Target) is not { } slide)
            {
                continue;
            }

            number++;
            output.Append($"\n<!-- Slide number: {number} -->\n");
            Shapes(slide.Root?.Element(P + "cSld")?.Element(P + "spTree"), output);

            var notesTarget = package.RelationshipsOf(target.Target).Values
                .FirstOrDefault(r => !r.External && r.Target.Contains("notesSlide", StringComparison.OrdinalIgnoreCase));
            if (notesTarget.Target is not null && package.Part(notesTarget.Target) is { } notes)
            {
                var notesText = NotesText(notes);
                if (notesText.Length > 0)
                {
                    output.Append("\n### Notes:\n").Append(notesText).Append('\n');
                }
            }
        }

        if (number == 0)
        {
            throw new DocumentConversionException($"{context.FileName} has no slides");
        }

        return output.ToString();
    }

    private static void Shapes(XElement? tree, StringBuilder output)
    {
        foreach (var shape in tree?.Elements() ?? [])
        {
            if (shape.Name == P + "sp")
            {
                var text = BodyText(shape.Element(P + "txBody"));
                if (text.Length == 0)
                {
                    continue;
                }

                var placeholder = (string?)shape.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph")?.Attribute("type");
                output.Append(placeholder is "title" or "ctrTitle" ? $"# {text.Replace("\n", " ")}\n\n" : $"{text}\n\n");
            }
            else if (shape.Name == P + "graphicFrame")
            {
                if (shape.Descendants(A + "tbl").FirstOrDefault() is { } table)
                {
                    var rows = table.Elements(A + "tr")
                        .Select(row => (IReadOnlyList<string>)row.Elements(A + "tc").Select(cell => BodyText(cell.Element(A + "txBody"))).ToList())
                        .ToList();
                    output.Append(MarkdownText.Table(rows)).Append('\n');
                }
            }
            else if (shape.Name == P + "pic")
            {
                var description = (string?)shape.Element(P + "nvPicPr")?.Element(P + "cNvPr")?.Attribute("descr");
                if (!string.IsNullOrWhiteSpace(description))
                {
                    output.Append($"[image: {description.Trim()}]\n\n");
                }
            }
            else if (shape.Name == P + "grpSp")
            {
                Shapes(shape, output);
            }
        }
    }

    /// <summary>A text body's paragraphs, one per line; indented levels become nested bullets.</summary>
    private static string BodyText(XElement? body)
    {
        if (body is null)
        {
            return string.Empty;
        }

        var lines = new List<string>();
        foreach (var paragraph in body.Elements(A + "p"))
        {
            var text = new StringBuilder();
            foreach (var part in paragraph.Elements())
            {
                if (part.Name == A + "r" || part.Name == A + "fld")
                {
                    text.Append(part.Element(A + "t")?.Value);
                }
                else if (part.Name == A + "br")
                {
                    text.Append('\n');
                }
            }

            var line = text.ToString().Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var level = (int?)paragraph.Element(A + "pPr")?.Attribute("lvl") ?? 0;
            lines.Add(level > 0 ? $"{new string(' ', (level - 1) * 2)}- {line}" : line);
        }

        return string.Join("\n", lines);
    }

    private static string NotesText(XDocument notes) =>
        string.Join("\n", notes.Root?.Element(P + "cSld")?.Element(P + "spTree")?.Elements(P + "sp")
            .Where(shape => (string?)shape.Element(P + "nvSpPr")?.Element(P + "nvPr")?.Element(P + "ph")?.Attribute("type") == "body")
            .Select(shape => BodyText(shape.Element(P + "txBody")))
            .Where(text => text.Length > 0) ?? []);
}
