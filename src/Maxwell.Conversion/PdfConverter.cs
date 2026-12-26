using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;
using UglyToad.PdfPig.Exceptions;

namespace Maxwell.Conversion;

/// <summary>
/// PDF → Markdown with PdfPig: the text of each page in reading order (multi-column layouts included),
/// paragraphs separated, words hyphenated across lines joined again, ligatures (ﬁ) as plain letters, and
/// headings recognised by their larger font. Each page starts with a <c>&lt;!-- Page N --&gt;</c> marker.
///
/// A PDF is positioned glyphs, not structure: tables come out as lines of text. Two kinds of page have no
/// text to give: scanned ones (images, no text layer), and ones whose fonts carry no character mapping
/// (the glyphs can't be turned back into letters - other tools print "(cid:12)" there). Those pages are
/// noted instead of passing on garbage; if no page is readable, the conversion fails so an external
/// converter with OCR can be tried.
/// </summary>
internal sealed partial class PdfConverter : IDocumentConverter
{
    public IReadOnlyCollection<string> Extensions { get; } = [".pdf"];

    public string Convert(Stream input, ConversionContext context)
    {
        PdfDocument document;
        try
        {
            var options = new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true };
            if (context.Password is { } password)
            {
                options.Password = password;
            }

            document = PdfDocument.Open(input, options);
        }
        catch (PdfDocumentEncryptedException ex)
        {
            throw context.Password is null
                ? new DocumentPasswordException($"{context.FileName} is password-protected", passwordGiven: false, ex)
                : new DocumentPasswordException($"wrong password for {context.FileName}", passwordGiven: true, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DocumentConversionException($"{context.FileName} isn't a PDF Maxwell can read: {ex.Message}", ex);
        }

        using (document)
        {
            var pages = new List<(int Number, string Text, bool HasImages)>();
            var sizes = new List<(double Size, int Count)>();
            var headingLines = new List<Dictionary<string, double>>();

            for (var number = 1; number <= document.NumberOfPages; number++)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var page = document.GetPage(number);
                var text = page.Letters.Count == 0 ? string.Empty : ContentOrderTextExtractor.GetText(page, true);
                pages.Add((number, text, page.Letters.Count == 0 && page.NumberOfImages > 0));
                headingLines.Add(LineSizes(page, sizes));
            }

            if (pages.All(p => string.IsNullOrWhiteSpace(p.Text)))
            {
                throw new DocumentConversionException(
                    $"{context.FileName} has no text layer ({pages.Count} page{(pages.Count == 1 ? "" : "s")} of images, probably scanned); reading it needs OCR");
            }

            if (pages.All(p => string.IsNullOrWhiteSpace(p.Text) || !IsReadable(p.Text)))
            {
                throw new DocumentConversionException(
                    $"{context.FileName}'s text can't be decoded (its fonts carry no character mapping); reading it needs OCR");
            }

            var headings = HeadingLevels(sizes);
            var output = new StringBuilder();
            var title = UsefulTitle(Clean(document.Information.Title));
            if (title.Length > 0)
            {
                output.Append($"# {title}\n\n");
            }

            output.Append($"{pages.Count} page{(pages.Count == 1 ? "" : "s")}\n");
            for (var i = 0; i < pages.Count; i++)
            {
                var (number, text, hasImages) = pages[i];
                output.Append($"\n<!-- Page {number} -->\n");
                if (string.IsNullOrWhiteSpace(text))
                {
                    output.Append(hasImages ? "(no text on this page: an image, perhaps scanned)\n" : "(blank page)\n");
                    continue;
                }

                if (!IsReadable(text))
                {
                    output.Append("(this page's text can't be decoded: its fonts carry no character mapping; it would need OCR)\n");
                    continue;
                }

                output.Append(Format(text, headingLines[i], headings, title)).Append('\n');
            }

            return output.ToString();
        }
    }

    /// <summary>
    /// The font size of each line on the page (keyed by its text), and the page's letters per size
    /// added to <paramref name="sizes"/> - to tell body text from headings.
    /// </summary>
    private static Dictionary<string, double> LineSizes(Page page, List<(double Size, int Count)> sizes)
    {
        var lines = new Dictionary<string, double>(StringComparer.Ordinal);
        if (page.Letters.Count == 0)
        {
            return lines;
        }

        var words = NearestNeighbourWordExtractor.Instance.GetWords(page.Letters);
        foreach (var block in DocstrumBoundingBoxes.Instance.GetBlocks(words))
        {
            foreach (var line in block.TextLines)
            {
                var letters = line.Words.SelectMany(w => w.Letters).Where(l => !string.IsNullOrWhiteSpace(l.Value)).ToList();
                if (letters.Count == 0)
                {
                    continue;
                }

                var size = Math.Round(letters.Average(l => l.PointSize), 1);
                sizes.Add((size, letters.Count));
                var key = Key(line.Text);
                if (key.Length > 0)
                {
                    lines.TryAdd(key, size);
                }
            }
        }

        return lines;
    }

    /// <summary>
    /// Font size → heading level (1-3) for sizes clearly bigger than the body text (the size most letters
    /// have). Only short-ish runs of text count; a document set in one size has no headings.
    /// </summary>
    private static Dictionary<double, int> HeadingLevels(List<(double Size, int Count)> sizes)
    {
        var bySize = sizes.GroupBy(s => s.Size).Select(g => (Size: g.Key, Letters: g.Sum(s => s.Count))).ToList();
        if (bySize.Count == 0)
        {
            return [];
        }

        var total = bySize.Sum(s => s.Letters);
        var body = bySize.MaxBy(s => s.Letters).Size;

        // Heading sizes are bigger than the body and used for a small share of the text.
        var headingSizes = bySize
            .Where(s => s.Size >= body * 1.15 && s.Letters < total * 0.15)
            .Select(s => s.Size)
            .OrderDescending()
            .ToList();

        var levels = new Dictionary<double, int>();
        for (var i = 0; i < headingSizes.Count; i++)
        {
            levels[headingSizes[i]] = Math.Min(i + 1, 3);
        }

        return levels;
    }

    /// <summary>Normalizes a page's text and marks its headings.</summary>
    private static string Format(string text, Dictionary<string, double> lineSizes, Dictionary<double, int> headings, string title)
    {
        var lines = Clean(text).Split('\n').ToList();
        JoinHyphenated(lines);

        var output = new StringBuilder();
        var titleKey = Key(title);
        string? heading = null; // a heading being collected: one that wraps onto a second line is one heading
        var headingLevel = 0;

        void FlushHeading()
        {
            if (heading is not null && !(headingLevel == 1 && titleKey.Length > 0 && Key(heading) == titleKey))
            {
                output.Append('\n').Append('#', headingLevel + 1).Append(' ').Append(heading).Append("\n\n");
            }

            heading = null;
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            var key = Key(line);
            if (key.Length > 0 && key.Length <= 150
                && lineSizes.TryGetValue(key, out var size) && headings.TryGetValue(size, out var level)
                && line.Any(char.IsLetter))
            {
                if (heading is not null && level == headingLevel && Continues(heading, line.Trim()))
                {
                    heading += " " + line.Trim();
                }
                else
                {
                    FlushHeading();
                    (heading, headingLevel) = (line.Trim(), level);
                }

                continue;
            }

            FlushHeading();
            output.Append(Bullet().Replace(line, "$1- ")).Append('\n');
        }

        FlushHeading();
        return output.ToString();
    }

    /// <summary>
    /// Whether a heading line goes on into the next one (a long title wrapped) rather than the next being a
    /// heading of its own: the first is long, ends mid-sentence (, : ; -), or the next starts in lowercase.
    /// </summary>
    internal static bool Continues(string heading, string next) =>
        heading.Length >= 40 || heading[^1] is ',' or ':' or ';' or '-' or '–' || (next.Length > 0 && char.IsLower(next[0]));

    /// <summary>The document's title, unless it's a placeholder ("untitled") or just a file name.</summary>
    internal static string UsefulTitle(string title) =>
        title.Length == 0
        || title.StartsWith("untitled", StringComparison.OrdinalIgnoreCase)
        || title.StartsWith("Microsoft Word - ", StringComparison.OrdinalIgnoreCase)
        || FileName().IsMatch(title)
            ? string.Empty
            : title;

    [GeneratedRegex(@"\.(pdf|docx?|xlsx?|pptx?|odt|rtf|txt|tex|html?)$", RegexOptions.IgnoreCase)]
    private static partial Regex FileName();

    /// <summary>"com-" at a line's end + "pile than" on the next → "compile" and "than".</summary>
    internal static void JoinHyphenated(List<string> lines)
    {
        for (var i = 0; i < lines.Count - 1; i++)
        {
            var line = lines[i].TrimEnd();
            var next = lines[i + 1].TrimStart();
            if (line.Length < 2 || !line.EndsWith('-') || !char.IsLetter(line[^2]) || next.Length == 0 || !char.IsLower(next[0]))
            {
                continue;
            }

            var space = next.IndexOf(' ');
            var rest = space < 0 ? next : next[..space];
            lines[i] = line[..^1] + rest;
            lines[i + 1] = space < 0 ? string.Empty : next[(space + 1)..];
            if (lines[i + 1].Length == 0)
            {
                lines.RemoveAt(i + 1);
            }
        }
    }

    /// <summary>
    /// Whether extracted text is text: in real prose most visible characters are letters (≈75-85%, less
    /// in tables of numbers); glyphs without a character mapping come out as runs of punctuation, digits
    /// and control characters instead.
    /// </summary>
    internal static bool IsReadable(string text)
    {
        int visible = 0, letters = 0, digits = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            visible++;
            if (char.IsLetter(c))
            {
                letters++;
            }
            else if (char.IsDigit(c))
            {
                digits++;
            }
        }

        // Very short pages (a page number, "Figure 3") can't be judged; let them through.
        return visible < 40 || letters >= visible * 0.5 || letters + digits >= visible * 0.7;
    }

    /// <summary>Ligatures and other compatibility characters as plain text (ﬁ → fi), tabs as spaces, no control characters.</summary>
    internal static string Clean(string? text) =>
        string.IsNullOrEmpty(text)
            ? string.Empty
            : ControlCharacters().Replace(text.Normalize(NormalizationForm.FormKC).Replace('\t', ' '), string.Empty).Trim();

    private static string Key(string line) => Whitespace().Replace(Clean(line), " ").Trim();

    [GeneratedRegex(@"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]")]
    private static partial Regex ControlCharacters();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    // A bullet character starting a line ("• item", "◦ item") → a Markdown list item.
    [GeneratedRegex(@"^(\s*)[•◦▪▫‣●○■□➢►–]\s+")]
    private static partial Regex Bullet();
}
