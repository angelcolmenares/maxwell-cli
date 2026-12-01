using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Maxwell.Agents.Conversion;

/// <summary>
/// The formulas of an .xlsx workbook, summarized per sheet. A formula filled down (or across) is one
/// line for the whole range - <c>B2:B731  =$B$1*A2/100/365</c> - shown as written in its first cell, so
/// the model sees how the sheet computes, not 730 near-identical formulas.
/// ExcelDataReader reads the values; it doesn't expose formulas, so they're read here from the XML.
/// </summary>
internal static partial class SpreadsheetFormulas
{
    private static readonly XmlReaderSettings Safe = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreWhitespace = true };

    /// <summary>Sheet name → one line per formula range, in sheet order (top to bottom, left to right).</summary>
    public static Dictionary<string, List<string>> Read(Stream xlsx, string fileName, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using var package = new OfficePackage(xlsx, fileName);
        const string workbookPart = "xl/workbook.xml";
        if (package.Part(workbookPart)?.Root is not { } workbook)
        {
            return result;
        }

        var ns = workbook.Name.Namespace;
        var relationships = package.RelationshipsOf(workbookPart);
        foreach (var sheet in workbook.Element(ns + "sheets")?.Elements(ns + "sheet") ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((string?)sheet.Attribute("name") is not { } name
                || (string?)sheet.Attribute(OfficePackage.Relationships + "id") is not { } id
                || !relationships.TryGetValue(id, out var target)
                || package.Open(target.Target) is not { } stream)
            {
                continue;
            }

            using (stream)
            {
                var lines = Summarize(ReadCells(stream, cancellationToken));
                if (lines.Count > 0)
                {
                    result[name] = lines;
                }
            }
        }

        return result;
    }

    /// <summary>Formula cells of one sheet: (column, row, formula), with shared formulas expanded.</summary>
    internal static List<(int Column, int Row, string Formula)> ReadCells(Stream sheetXml, CancellationToken cancellationToken)
    {
        var cells = new List<(int, int, string)>();
        var masters = new Dictionary<string, (int Column, int Row, string Formula)>(StringComparer.Ordinal);
        using var reader = XmlReader.Create(sheetXml, Safe);
        string? cell = null;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            if (reader.LocalName == "c")
            {
                cell = reader.GetAttribute("r");
                continue;
            }

            if (reader.LocalName != "f" || cell is null || !TryParseCell(cell, out var column, out var row))
            {
                continue;
            }

            if (cells.Count % 1024 == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var type = reader.GetAttribute("t");
            var sharedIndex = reader.GetAttribute("si");
            var text = reader.IsEmptyElement ? string.Empty : reader.ReadElementContentAsString();
            if (type == "dataTable")
            {
                continue;
            }

            if (type == "shared" && sharedIndex is not null)
            {
                if (text.Length > 0)
                {
                    masters[sharedIndex] = (column, row, text);
                }
                else if (masters.TryGetValue(sharedIndex, out var master))
                {
                    // A shared formula's other cells only point at the first one: shift it to this cell.
                    text = Shift(master.Formula, row - master.Row, column - master.Column);
                }
            }

            if (text.Length > 0)
            {
                cells.Add((column, row, text));
            }
        }

        return cells;
    }

    /// <summary>Groups cells that hold "the same" formula (equal once made relative) along a column or a row.</summary>
    internal static List<string> Summarize(List<(int Column, int Row, string Formula)> cells)
    {
        var groups = new List<(int Column, int FirstRow, int LastRow, int LastColumn, string Key, string Formula)>();
        var byColumn = cells.OrderBy(c => c.Column).ThenBy(c => c.Row);
        foreach (var (column, row, formula) in byColumn)
        {
            var key = Relative(formula, row, column);
            if (groups.Count > 0 && groups[^1] is var last
                && last.Column == column && last.LastRow == row - 1 && last.Key == key)
            {
                groups[^1] = last with { LastRow = row };
            }
            else
            {
                groups.Add((column, row, row, column, key, formula));
            }
        }

        // Single cells with the same relative formula side by side (filled across) become one range.
        var merged = new List<(int Column, int FirstRow, int LastRow, int LastColumn, string Key, string Formula)>();
        foreach (var group in groups.OrderBy(g => g.FirstRow).ThenBy(g => g.Column))
        {
            var index = merged.FindIndex(m => m.FirstRow == group.FirstRow && m.LastRow == group.LastRow
                                              && m.LastColumn == group.Column - 1 && m.Key == group.Key);
            if (index >= 0)
            {
                merged[index] = merged[index] with { LastColumn = group.Column };
            }
            else
            {
                merged.Add(group);
            }
        }

        return merged
            .OrderBy(g => g.FirstRow).ThenBy(g => g.Column)
            .Select(g =>
            {
                var first = $"{ColumnName(g.Column)}{g.FirstRow}";
                var last = $"{ColumnName(g.LastColumn)}{g.LastRow}";
                return $"{(first == last ? first : $"{first}:{last}")}  ={g.Formula}";
            })
            .ToList();
    }

    // A cell reference outside quotes: optional sheet prefix is left alone; $ marks absolute parts.
    // Not preceded by a letter/digit/_/. (so LOG10 or a defined name isn't one), not followed by ( (a function).
    [GeneratedRegex(@"(?<![A-Za-z0-9_.\$])(\$?)([A-Z]{1,3})(\$?)([0-9]{1,7})(?![A-Za-z0-9_(])")]
    private static partial Regex CellReference();

    /// <summary>The formula with relative references written as offsets: equal for every cell of a fill.</summary>
    internal static string Relative(string formula, int row, int column) =>
        Rewrite(formula, (absColumn, col, absRow, r) =>
            $"{(absColumn ? "$" + ColumnName(col) : $"C[{col - column}]")}{(absRow ? "$" + r : $"R[{r - row}]")}");

    /// <summary>The formula as it reads <paramref name="rows"/> down and <paramref name="columns"/> right.</summary>
    internal static string Shift(string formula, int rows, int columns) =>
        Rewrite(formula, (absColumn, col, absRow, r) =>
            $"{(absColumn ? "$" : "")}{ColumnName(absColumn ? col : Math.Max(1, col + columns))}{(absRow ? "$" : "")}{(absRow ? r : Math.Max(1, r + rows))}");

    private static string Rewrite(string formula, Func<bool, int, bool, int, string> reference)
    {
        // Only outside string literals ("..."); quotes split the formula into alternating parts.
        var parts = formula.Split('"');
        for (var i = 0; i < parts.Length; i += 2)
        {
            parts[i] = CellReference().Replace(parts[i], m =>
                reference(m.Groups[1].Length > 0, ColumnIndex(m.Groups[2].Value), m.Groups[3].Length > 0, int.Parse(m.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture)));
        }

        return string.Join('"', parts);
    }

    internal static bool TryParseCell(string reference, out int column, out int row)
    {
        var letters = 0;
        while (letters < reference.Length && char.IsAsciiLetterUpper(reference[letters]))
        {
            letters++;
        }

        column = letters is > 0 and <= 3 ? ColumnIndex(reference[..letters]) : 0;
        row = 0;
        return column > 0 && int.TryParse(reference.AsSpan(letters), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out row) && row > 0;
    }

    internal static int ColumnIndex(string letters)
    {
        var index = 0;
        foreach (var letter in letters)
        {
            index = index * 26 + (letter - 'A' + 1);
        }

        return index;
    }

    internal static string ColumnName(int index)
    {
        var name = new StringBuilder();
        for (; index > 0; index = (index - 1) / 26)
        {
            name.Insert(0, (char)('A' + (index - 1) % 26));
        }

        return name.ToString();
    }
}
