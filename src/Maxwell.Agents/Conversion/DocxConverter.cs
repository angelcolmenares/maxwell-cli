using System.Text;
using System.Xml.Linq;

namespace Maxwell.Agents.Conversion;

/// <summary>
/// Word (.docx) → Markdown: headings (from the paragraph's style or outline level), bullet and numbered
/// lists (nested), bold/italic, links, tables, image descriptions, and footnotes/endnotes (as Markdown
/// footnotes at the end). Comments, tracked deletions and headers/footers are left out.
/// </summary>
internal sealed class DocxConverter : IDocumentConverter
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";

    public IReadOnlyCollection<string> Extensions { get; } = [".docx", ".docm", ".dotx"];

    public string Convert(Stream input, ConversionContext context)
    {
        using var package = new OfficePackage(input, context.FileName);
        const string mainPart = "word/document.xml";
        var document = package.RequiredPart(mainPart);
        var reader = new Reader(
            Styles.Load(package.Part("word/styles.xml")),
            Numbering.Load(package.Part("word/numbering.xml")),
            package.RelationshipsOf(mainPart),
            context.CancellationToken);

        var body = document.Root?.Element(W + "body")
                   ?? throw new DocumentConversionException($"{context.FileName} has no document body");
        var output = new StringBuilder();
        reader.Blocks(body, output);
        reader.Notes(package.Part("word/footnotes.xml"), "footnote", output);
        reader.Notes(package.Part("word/endnotes.xml"), "endnote", output);
        return output.ToString();
    }

    private sealed class Reader(
        Styles styles,
        Numbering numbering,
        Dictionary<string, (string Target, bool External)> links,
        CancellationToken cancellationToken)
    {
        // Numbered lists count per (numId, level); a new list restarts when its numId changes.
        private readonly Dictionary<(string, int), int> _counters = [];

        // The kind of the list being written ("-" or "1."), so a bullet list followed by a numbered one is
        // separated by a blank line (Markdown would otherwise read them as one list).
        private string? _listKind;

        // Footnote/endnote references met in the text, in order: (kind, id) → the label used ("1", "e1").
        private readonly Dictionary<(string Kind, string Id), string> _notes = [];

        /// <summary>Writes the notes referenced in the text, as Markdown footnotes.</summary>
        public void Notes(XDocument? part, string kind, StringBuilder output)
        {
            var referenced = _notes.Where(n => n.Key.Kind == kind).ToList();
            if (part?.Root is null || referenced.Count == 0)
            {
                return;
            }

            var byId = part.Root.Elements(W + kind)
                .Where(n => (string?)n.Attribute(W + "id") is not null)
                .GroupBy(n => (string)n.Attribute(W + "id")!)
                .ToDictionary(g => g.Key, g => g.First());
            output.Append('\n');
            foreach (var ((_, id), label) in referenced)
            {
                if (byId.TryGetValue(id, out var note))
                {
                    var text = string.Join(" ", note.Elements(W + "p").Select(p => Inline(p).Trim()).Where(t => t.Length > 0));
                    output.Append($"[^{label}]: {text}\n");
                }
            }
        }

        private string NoteLabel(string kind, string id)
        {
            if (!_notes.TryGetValue((kind, id), out var label))
            {
                var count = _notes.Count(n => n.Key.Kind == kind) + 1;
                label = kind == "footnote" ? count.ToString(System.Globalization.CultureInfo.InvariantCulture) : $"e{count}";
                _notes[(kind, id)] = label;
            }

            return label;
        }

        public void Blocks(XElement container, StringBuilder output)
        {
            foreach (var element in container.Elements())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (element.Name == W + "p")
                {
                    Paragraph(element, output);
                }
                else if (element.Name == W + "tbl")
                {
                    _listKind = null;
                    output.Append('\n').Append(Table(element)).Append('\n');
                }
                else if (element.Name == W + "sdt")
                {
                    // A content control (e.g. a table of contents): its content is ordinary blocks.
                    if (element.Element(W + "sdtContent") is { } content)
                    {
                        Blocks(content, output);
                    }
                }
            }
        }

        private void Paragraph(XElement paragraph, StringBuilder output)
        {
            var text = Inline(paragraph).Trim();
            var properties = paragraph.Element(W + "pPr");
            var styleId = (string?)properties?.Element(W + "pStyle")?.Attribute(W + "val");

            var heading = HeadingLevel(properties, styleId);
            var item = heading > 0 || text.Length == 0 ? null : ListItem(properties, styleId);
            if (item is null)
            {
                _listKind = null;
            }

            if (heading > 0)
            {
                if (text.Length > 0)
                {
                    output.Append('\n').Append('#', heading).Append(' ').Append(text.Replace("\n", " ")).Append("\n\n");
                }

                return;
            }

            if (text.Length == 0)
            {
                return;
            }

            if (item is { } listItem)
            {
                var kind = listItem.Marker == "-" ? "-" : "1.";
                if (_listKind is not null && _listKind != kind && listItem.Level == 0)
                {
                    output.Append('\n');
                }

                _listKind = listItem.Level == 0 ? kind : _listKind ?? kind;
                output.Append(new string(' ', listItem.Level * 3)).Append(listItem.Marker).Append(' ')
                      .Append(text.Replace("\n", "\n" + new string(' ', listItem.Level * 3 + listItem.Marker.Length + 1)))
                      .Append('\n');
                return;
            }

            output.Append('\n').Append(text).Append("\n\n");
        }

        private int HeadingLevel(XElement? properties, string? styleId)
        {
            if ((int?)properties?.Element(W + "outlineLvl")?.Attribute(W + "val") is { } outline and >= 0 and < 9)
            {
                return Math.Min(outline + 1, 6);
            }

            return styleId is null ? 0 : styles.HeadingLevel(styleId);
        }

        private (int Level, string Marker)? ListItem(XElement? properties, string? styleId)
        {
            var numberingProperties = properties?.Element(W + "numPr") ?? styles.NumberingProperties(styleId);
            var numId = (string?)numberingProperties?.Element(W + "numId")?.Attribute(W + "val");
            if (numId is null or "0")
            {
                return null;
            }

            var level = (int?)numberingProperties!.Element(W + "ilvl")?.Attribute(W + "val") ?? 0;
            if (numbering.IsBullet(numId, level))
            {
                return (level, "-");
            }

            // Deeper levels restart when a shallower item comes along.
            foreach (var key in _counters.Keys.Where(k => k.Item1 == numId && k.Item2 > level).ToList())
            {
                _counters.Remove(key);
            }

            var number = _counters.GetValueOrDefault((numId, level)) + 1;
            _counters[(numId, level)] = number;
            return (level, $"{number}.");
        }

        /// <summary>A paragraph's text with emphasis and links.</summary>
        public string Inline(XElement paragraph)
        {
            var segments = new List<(string Text, bool Bold, bool Italic, string? Link)>();
            Collect(paragraph, segments, link: null);

            // Merge neighbours with the same formatting, so "**a****b**" becomes "**ab**".
            var merged = new List<(string Text, bool Bold, bool Italic, string? Link)>();
            foreach (var segment in segments)
            {
                if (merged.Count > 0 && merged[^1] is var last
                    && last.Bold == segment.Bold && last.Italic == segment.Italic && last.Link == segment.Link)
                {
                    merged[^1] = last with { Text = last.Text + segment.Text };
                }
                else
                {
                    merged.Add(segment);
                }
            }

            var text = new StringBuilder();
            foreach (var (content, bold, italic, link) in merged)
            {
                var piece = content;
                if (bold && piece.Trim().Length > 0)
                {
                    piece = MarkdownText.Emphasize(piece, "**");
                }

                if (italic && piece.Trim().Length > 0)
                {
                    piece = MarkdownText.Emphasize(piece, "*");
                }

                text.Append(link is null || piece.Trim().Length == 0 ? piece : $"[{piece.Trim()}]({link})");
            }

            return text.ToString();
        }

        private void Collect(XElement element, List<(string, bool, bool, string?)> segments, string? link)
        {
            foreach (var child in element.Elements())
            {
                if (child.Name == W + "r")
                {
                    Run(child, segments, link);
                }
                else if (child.Name == W + "hyperlink")
                {
                    var target = (string?)child.Attribute(OfficePackage.Relationships + "id") is { } id
                                 && links.TryGetValue(id, out var rel) && rel.External
                        ? rel.Target
                        : null;
                    Collect(child, segments, target ?? link);
                }
                else if (child.Name == W + "pPr" || child.Name == W + "del" || child.Name == W + "moveFrom")
                {
                    // Properties, and text tracked as deleted: not part of the visible text.
                }
                else
                {
                    // Inserted text, smart tags, simple fields, content controls...: look inside.
                    Collect(child, segments, link);
                }
            }
        }

        private void Run(XElement run, List<(string, bool, bool, string?)> segments, string? link)
        {
            var properties = run.Element(W + "rPr");
            var bold = IsOn(properties?.Element(W + "b"));
            var italic = IsOn(properties?.Element(W + "i"));
            var text = new StringBuilder();
            foreach (var part in run.Elements())
            {
                if (part.Name == W + "t")
                {
                    text.Append(part.Value);
                }
                else if (part.Name == W + "tab")
                {
                    text.Append(' ');
                }
                else if (part.Name == W + "br" || part.Name == W + "cr")
                {
                    text.Append('\n');
                }
                else if ((part.Name == W + "footnoteReference" || part.Name == W + "endnoteReference")
                         && (string?)part.Attribute(W + "id") is { } noteId)
                {
                    text.Append($"[^{NoteLabel(part.Name == W + "footnoteReference" ? "footnote" : "endnote", noteId)}]");
                }
                else if (part.Name == W + "noBreakHyphen")
                {
                    text.Append('-');
                }
                else if (part.Name == W + "drawing")
                {
                    var description = part.Descendants(Wp + "docPr").Select(d => (string?)d.Attribute("descr")).FirstOrDefault(d => !string.IsNullOrWhiteSpace(d));
                    if (description is not null)
                    {
                        text.Append($"[image: {description.Trim()}]");
                    }
                }
            }

            if (text.Length > 0)
            {
                segments.Add((text.ToString(), bold, italic, link));
            }
        }

        private static bool IsOn(XElement? toggle) =>
            toggle is not null && (string?)toggle.Attribute(W + "val") is not ("0" or "false" or "off");

        private string Table(XElement table)
        {
            var rows = new List<IReadOnlyList<string>>();
            foreach (var row in table.Elements(W + "tr"))
            {
                var cells = new List<string>();
                foreach (var cell in row.Elements(W + "tc"))
                {
                    // A cell holds paragraphs (and possibly a nested table, read as text).
                    var paragraphs = cell.Descendants(W + "p").Select(p => Inline(p).Trim()).Where(t => t.Length > 0);
                    cells.Add(string.Join("\n", paragraphs));

                    // A cell spanning columns: keep the grid by adding empty cells.
                    var span = (int?)cell.Element(W + "tcPr")?.Element(W + "gridSpan")?.Attribute(W + "val") ?? 1;
                    for (var extra = 1; extra < span; extra++)
                    {
                        cells.Add(string.Empty);
                    }
                }

                rows.Add(cells);
            }

            return MarkdownText.Table(rows);
        }
    }

    /// <summary>Paragraph styles: which are headings, and which carry list numbering.</summary>
    private sealed class Styles
    {
        private readonly Dictionary<string, XElement> _byId = new(StringComparer.Ordinal);

        public static Styles Load(XDocument? part)
        {
            var styles = new Styles();
            foreach (var style in part?.Root?.Elements(W + "style") ?? [])
            {
                if ((string?)style.Attribute(W + "styleId") is { } id)
                {
                    styles._byId[id] = style;
                }
            }

            return styles;
        }

        public int HeadingLevel(string styleId)
        {
            // Follow basedOn a few steps: "My Heading" based on "Heading 2" is a level-2 heading.
            for (var (id, hops) = (styleId, 0); id is not null && hops < 10; hops++)
            {
                if (!_byId.TryGetValue(id, out var style))
                {
                    return LevelFromName(id);
                }

                var outline = (int?)style.Element(W + "pPr")?.Element(W + "outlineLvl")?.Attribute(W + "val");
                if (outline is >= 0 and < 9)
                {
                    return Math.Min(outline.Value + 1, 6);
                }

                var level = LevelFromName((string?)style.Element(W + "name")?.Attribute(W + "val") ?? id);
                if (level > 0)
                {
                    return level;
                }

                id = (string?)style.Element(W + "basedOn")?.Attribute(W + "val");
            }

            return 0;
        }

        private static int LevelFromName(string name)
        {
            var normalized = name.Replace(" ", string.Empty).ToLowerInvariant();
            if (normalized is "title")
            {
                return 1;
            }

            if (normalized is "subtitle")
            {
                return 2;
            }

            return normalized.StartsWith("heading", StringComparison.Ordinal)
                   && int.TryParse(normalized["heading".Length..], out var level) && level is >= 1 and <= 9
                ? Math.Min(level, 6)
                : 0;
        }

        public XElement? NumberingProperties(string? styleId) =>
            styleId is not null && _byId.TryGetValue(styleId, out var style)
                ? style.Element(W + "pPr")?.Element(W + "numPr")
                : null;
    }

    /// <summary>List definitions: whether a (list, level) is bulleted or numbered.</summary>
    private sealed class Numbering
    {
        private readonly Dictionary<string, string> _abstractByNum = new(StringComparer.Ordinal);
        private readonly Dictionary<(string, int), string> _formats = [];

        public static Numbering Load(XDocument? part)
        {
            var numbering = new Numbering();
            var root = part?.Root;
            if (root is null)
            {
                return numbering;
            }

            foreach (var abstractNum in root.Elements(W + "abstractNum"))
            {
                var id = (string?)abstractNum.Attribute(W + "abstractNumId");
                if (id is null)
                {
                    continue;
                }

                foreach (var level in abstractNum.Elements(W + "lvl"))
                {
                    var index = (int?)level.Attribute(W + "ilvl") ?? 0;
                    numbering._formats[(id, index)] = (string?)level.Element(W + "numFmt")?.Attribute(W + "val") ?? "decimal";
                }
            }

            foreach (var num in root.Elements(W + "num"))
            {
                if ((string?)num.Attribute(W + "numId") is { } numId
                    && (string?)num.Element(W + "abstractNumId")?.Attribute(W + "val") is { } abstractId)
                {
                    numbering._abstractByNum[numId] = abstractId;
                }
            }

            return numbering;
        }

        public bool IsBullet(string numId, int level) =>
            !_abstractByNum.TryGetValue(numId, out var abstractId)
            || !_formats.TryGetValue((abstractId, level), out var format)
            || format is "bullet" or "none";
    }
}
