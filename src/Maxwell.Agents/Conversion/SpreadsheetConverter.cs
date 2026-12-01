using System.Globalization;
using System.Text;
using ExcelDataReader;

namespace Maxwell.Agents.Conversion;

/// <summary>
/// Excel (.xlsx, .xlsm, .xlsb and the old binary .xls) → Markdown: per sheet, a <c>## Sheet</c> heading,
/// its size, a table (the first row as the header) and, for .xlsx/.xlsm, a summary of its formulas.
/// Values are what's stored in the cells (formulas as their last computed result); dates as ISO dates.
///
/// As an @file attachment a long sheet is sampled - its first and last rows - so one big sheet can't
/// fill the context; the <c>read</c> tool gets every row (<see cref="ConversionContext.Complete"/>).
/// </summary>
internal sealed class SpreadsheetConverter : IDocumentConverter
{
    /// <summary>Rows shown from the top of a long sheet in an attachment (the header included).</summary>
    internal const int HeadRows = 30;

    /// <summary>Rows shown from the bottom of a long sheet in an attachment.</summary>
    internal const int TailRows = 10;

    /// <summary>Sheets up to this many rows are shown whole even in an attachment (sampling would hide little).</summary>
    internal const int SampleAbove = HeadRows + TailRows + 10;

    /// <summary>Rows read per sheet even for <c>read</c>; beyond that the output says how many more there are.</summary>
    internal const int MaxRowsPerSheet = 50_000;

    /// <summary>Formula ranges listed per sheet.</summary>
    internal const int MaxFormulaLines = 60;

    static SpreadsheetConverter()
    {
        // .xls files store text in legacy code pages (Windows-1252 and friends).
        System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public IReadOnlyCollection<string> Extensions { get; } = [".xlsx", ".xlsm", ".xlsb", ".xls"];

    public string Convert(Stream input, ConversionContext context)
    {
        var formulas = ReadFormulas(input, context);
        input.Position = 0;

        IExcelDataReader reader;
        try
        {
            reader = ExcelReaderFactory.CreateReader(input, new ExcelReaderConfiguration { LeaveOpen = true });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new DocumentConversionException($"{context.FileName} isn't a spreadsheet Maxwell can read: {ex.Message}", ex);
        }

        using (reader)
        {
            var output = new StringBuilder();
            do
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                Sheet(reader, output, formulas.GetValueOrDefault(reader.Name ?? string.Empty), context);
            }
            while (reader.NextResult());

            return output.ToString();
        }
    }

    /// <summary>Formulas, for .xlsx/.xlsm (a zip package). Not available for .xls/.xlsb - their values still are.</summary>
    private static Dictionary<string, List<string>> ReadFormulas(Stream input, ConversionContext context)
    {
        Span<byte> signature = stackalloc byte[2];
        var isZip = input.ReadAtLeast(signature, 2, throwOnEndOfStream: false) == 2 && signature[0] == (byte)'P' && signature[1] == (byte)'K';
        input.Position = 0;
        if (!isZip || Path.GetExtension(context.FileName).Equals(".xlsb", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        try
        {
            return SpreadsheetFormulas.Read(input, context.FileName, context.CancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return []; // the values matter more; a formula we can't parse shouldn't cost the whole sheet
        }
    }

    private static void Sheet(IExcelDataReader reader, StringBuilder output, List<string>? formulas, ConversionContext context)
    {
        // (row number in the sheet, cells) - row numbers are kept so the model can match them to formulas.
        var rows = new List<(int Row, string[] Cells)>();
        var sheetRow = 0;
        var more = 0;
        while (reader.Read())
        {
            sheetRow++;
            if (rows.Count >= MaxRowsPerSheet)
            {
                more++;
                continue;
            }

            if (sheetRow % 256 == 0)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
            }

            var cells = new string[reader.FieldCount];
            for (var i = 0; i < cells.Length; i++)
            {
                cells[i] = Format(reader.GetValue(i));
            }

            rows.Add((sheetRow, cells));
        }

        // The sheet's unused grid: empty rows at either end, empty columns on the right.
        while (rows.Count > 0 && rows[^1].Cells.All(string.IsNullOrEmpty))
        {
            rows.RemoveAt(rows.Count - 1);
        }

        while (rows.Count > 0 && rows[0].Cells.All(string.IsNullOrEmpty))
        {
            rows.RemoveAt(0);
        }

        var hidden = reader.VisibleState is "hidden" or "veryhidden" ? " (hidden sheet)" : string.Empty;
        output.Append($"\n## {reader.Name}{hidden}\n\n");
        if (rows.Count == 0)
        {
            output.Append("(empty)\n");
            AppendFormulas(output, formulas);
            return;
        }

        var width = rows.Max(r => Array.FindLastIndex(r.Cells, c => c.Length > 0) + 1);
        IReadOnlyList<string> Cells((int Row, string[] Cells) row) => row.Cells.Take(width).ToList();

        var total = rows.Count + more;
        var range = $"rows {rows[0].Row}–{rows[^1].Row + more}";
        if (!context.Complete && rows.Count > SampleAbove)
        {
            // An attachment: the first and last rows, and where to get the rest.
            var head = rows.Take(HeadRows).ToList();
            var tail = rows.Skip(rows.Count - TailRows).ToList();
            output.Append($"{total} rows × {width} columns ({range}). Showing rows {head[0].Row}–{head[^1].Row} and {tail[0].Row}–{tail[^1].Row}; ")
                  .Append("use the read tool on the file for every row.\n\n");
            output.Append(MarkdownText.Table(head.Select(Cells).ToList()));
            output.Append($"\n[rows {head[^1].Row + 1}–{tail[0].Row - 1} not shown]\n\n");
            output.Append(MarkdownText.Table([Cells(rows[0]), .. tail.Select(Cells)]));
            output.Append("(the last rows, under the sheet's first row as header)\n");
        }
        else
        {
            if (total > SampleAbove)
            {
                output.Append($"{total} rows × {width} columns ({range}).\n\n");
            }

            output.Append(MarkdownText.Table(rows.Select(Cells).ToList()));
            if (more > 0)
            {
                output.Append($"\n[{more} more rows not shown; the sheet has {total} rows]\n");
            }
        }

        AppendFormulas(output, formulas);
    }

    private static void AppendFormulas(StringBuilder output, List<string>? formulas)
    {
        if (formulas is not { Count: > 0 })
        {
            return;
        }

        output.Append("\nFormulas (a range means the formula is filled across it; shown as in its first cell):\n\n");
        foreach (var line in formulas.Take(MaxFormulaLines))
        {
            output.Append("- `").Append(line.Replace("`", "'", StringComparison.Ordinal)).Append("`\n");
        }

        if (formulas.Count > MaxFormulaLines)
        {
            output.Append($"- … {formulas.Count - MaxFormulaLines} more formula ranges\n");
        }
    }

    internal static string Format(object? value) => value switch
    {
        null => string.Empty,
        DateTime { TimeOfDay.Ticks: 0 } date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime dateTime => dateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        TimeSpan time => time.ToString("c", CultureInfo.InvariantCulture),
        // 10 significant digits: a computed 3924.65684733033 reads 3924.656847, 0.1 stays 0.1.
        double number => number.ToString("G10", CultureInfo.InvariantCulture),
        bool flag => flag ? "TRUE" : "FALSE",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };
}
