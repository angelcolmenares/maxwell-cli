using System.Text;
using System.Text.RegularExpressions;

namespace Maxwell.App.Rendering.Markdown;

/// <summary>
/// Renders a GitHub-style pipe table with box-drawing borders, fitted to the terminal width:
/// columns shrink (widest first) and cell text wraps when the table is too wide.
///
/// <code>
/// ┌────────┬───────┐
/// │ Tool   │  Time │
/// ├────────┼───────┤
/// │ bash   │ 12.4s │
/// └────────┴───────┘
/// </code>
/// </summary>
internal static partial class MarkdownTable
{
    private enum Alignment { Left, Center, Right }

    [GeneratedRegex(@"^\s*:?-{1,}:?\s*$")]
    private static partial Regex SeparatorCell();

    /// <summary>The rendered lines, or null when <paramref name="rows"/> isn't a table (no |---| row) or the terminal is too narrow.</summary>
    public static List<List<Segment>>? Render(IReadOnlyList<string> rows, int width)
    {
        var cells = rows.Select(SplitRow).ToList();
        var separator = cells.FindIndex(row => row.Count > 0 && row.All(cell => SeparatorCell().IsMatch(cell)));
        if (separator < 1)
        {
            return null;
        }

        var columns = cells.Max(row => row.Count);
        var alignments = Enumerable.Range(0, columns)
            .Select(i => i < cells[separator].Count ? ParseAlignment(cells[separator][i]) : Alignment.Left)
            .ToArray();

        var header = cells.Take(separator).Select(row => FormatRow(row, columns, TextStyle.Bold)).ToList();
        var body = cells.Skip(separator + 1).Select(row => FormatRow(row, columns, TextStyle.None)).ToList();

        // Each column costs "│ " + content + " " and the table one closing "│".
        var available = width - (3 * columns + 1);
        if (available < 3 * columns)
        {
            return null;
        }

        var widths = Enumerable.Range(0, columns)
            .Select(i => Math.Max(1, header.Concat(body).Max(row => Length(row[i]))))
            .ToArray();

        while (widths.Sum() > available)
        {
            var widest = Array.IndexOf(widths, widths.Max());
            widths[widest]--;
        }

        var lines = new List<List<Segment>> { Border('┌', '┬', '┐', widths) };
        foreach (var row in header)
        {
            lines.AddRange(RowLines(row, widths, alignments));
        }

        lines.Add(Border('├', '┼', '┤', widths));
        foreach (var row in body)
        {
            lines.AddRange(RowLines(row, widths, alignments));
        }

        lines.Add(Border('└', '┴', '┘', widths));
        return lines;
    }

    /// <summary>Splits "| a | b \| c | `x|y` |" into cells, honouring escaped pipes and pipes inside code.</summary>
    internal static List<string> SplitRow(string row)
    {
        var trimmed = row.Trim();
        if (trimmed.StartsWith('|'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.EndsWith('|') && !trimmed.EndsWith("\\|", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^1];
        }

        var cells = new List<string>();
        var current = new StringBuilder();
        var inCode = false;
        for (var i = 0; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            if (c == '\\' && i + 1 < trimmed.Length && trimmed[i + 1] == '|')
            {
                current.Append('|');
                i++;
            }
            else if (c == '`')
            {
                inCode = !inCode;
                current.Append(c);
            }
            else if (c == '|' && !inCode)
            {
                cells.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        cells.Add(current.ToString().Trim());
        return cells;
    }

    private static Alignment ParseAlignment(string cell)
    {
        var text = cell.Trim();
        return (text.StartsWith(':'), text.EndsWith(':')) switch
        {
            (true, true) => Alignment.Center,
            (false, true) => Alignment.Right,
            _ => Alignment.Left,
        };
    }

    /// <summary>Each cell as a list of words, each word a list of styled segments.</summary>
    private static List<List<List<Segment>>> FormatRow(List<string> row, int columns, TextStyle baseStyle) =>
        Enumerable.Range(0, columns)
            .Select(i =>
            {
                var formatter = new InlineFormatter();
                var text = i < row.Count ? row[i] : string.Empty;
                return text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Select(word => formatter.Format(word, baseStyle))
                    .Where(word => word.Count > 0)
                    .ToList();
            })
            .ToList();

    private static int Length(List<List<Segment>> words) =>
        words.Count == 0 ? 0 : words.Sum(Width) + words.Count - 1;

    private static int Width(List<Segment> segments) => segments.Sum(s => TextWidth.Of(s.Text));

    private static List<Segment> Border(char left, char middle, char right, int[] widths)
    {
        var line = new StringBuilder().Append(left);
        for (var i = 0; i < widths.Length; i++)
        {
            line.Append('─', widths[i] + 2).Append(i == widths.Length - 1 ? right : middle);
        }

        return [new Segment(line.ToString(), TextStyle.Muted)];
    }

    private static IEnumerable<List<Segment>> RowLines(List<List<List<Segment>>> row, int[] widths, Alignment[] alignments)
    {
        var wrapped = row.Select((cell, i) => Wrap(cell, widths[i])).ToList();
        var height = wrapped.Max(cell => cell.Count);

        for (var lineIndex = 0; lineIndex < height; lineIndex++)
        {
            var line = new List<Segment>();
            for (var column = 0; column < widths.Length; column++)
            {
                line.Add(new Segment(column == 0 ? "│ " : " │ ", TextStyle.Muted));
                var content = lineIndex < wrapped[column].Count ? wrapped[column][lineIndex] : [];
                var padding = Math.Max(0, widths[column] - Width(content));
                var (left, right) = alignments[column] switch
                {
                    Alignment.Right => (padding, 0),
                    Alignment.Center => (padding / 2, padding - padding / 2),
                    _ => (0, padding),
                };

                if (left > 0) line.Add(new Segment(new string(' ', left), TextStyle.None));
                line.AddRange(content);
                if (right > 0) line.Add(new Segment(new string(' ', right), TextStyle.None));
            }

            line.Add(new Segment(" │", TextStyle.Muted));
            yield return line;
        }
    }

    /// <summary>Word-wraps a cell to <paramref name="width"/>; words longer than the width are split.</summary>
    private static List<List<Segment>> Wrap(List<List<Segment>> words, int width)
    {
        var lines = new List<List<Segment>> { new() };
        var used = 0;

        foreach (var word in words)
        {
            var length = Width(word);
            if (used > 0 && used + 1 + length > width)
            {
                lines.Add([]);
                used = 0;
            }

            if (used > 0)
            {
                lines[^1].Add(new Segment(" ", TextStyle.None));
                used++;
            }

            foreach (var segment in word)
            {
                var text = segment.Text;
                while (used + TextWidth.Of(text) > width)
                {
                    // Split a too-long word between whole characters (never inside an emoji).
                    var (head, tail) = TextWidth.Split(text, width - used);
                    if (used > 0 && TextWidth.Of(head) > width - used)
                    {
                        head = string.Empty; // not even one character fits here: start a new line
                        tail = text;
                    }

                    if (head.Length > 0)
                    {
                        lines[^1].Add(segment with { Text = head });
                        used += TextWidth.Of(head);
                    }

                    text = tail;
                    if (text.Length == 0)
                    {
                        break; // a single character wider than the column: it overflows, nothing left
                    }

                    lines.Add([]);
                    used = 0;
                }

                if (text.Length > 0)
                {
                    lines[^1].Add(segment with { Text = text });
                    used += TextWidth.Of(text);
                }
            }
        }

        return lines;
    }
}
