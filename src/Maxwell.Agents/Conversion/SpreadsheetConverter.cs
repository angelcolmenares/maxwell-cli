using System.Globalization;
using System.Text;
using ExcelDataReader;

namespace Maxwell.Agents.Conversion;

/// <summary>
/// Excel (.xlsx, .xlsm, .xlsb and the old binary .xls) → Markdown: a <c>## Sheet</c> heading and a table
/// per sheet, the first row as the header. Values are what's stored in the cell (formulas as their last
/// computed result); dates as ISO dates. Very long sheets are cut with a note.
/// </summary>
internal sealed class SpreadsheetConverter : IDocumentConverter
{
    /// <summary>Rows written per sheet; beyond that the model gets a note (and can open the file another way).</summary>
    internal const int MaxRowsPerSheet = 2000;

    static SpreadsheetConverter()
    {
        // .xls files store text in legacy code pages (Windows-1252 and friends).
        System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public IReadOnlyCollection<string> Extensions { get; } = [".xlsx", ".xlsm", ".xlsb", ".xls"];

    public string Convert(Stream input, ConversionContext context)
    {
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
                Sheet(reader, output, context.CancellationToken);
            }
            while (reader.NextResult());

            return output.ToString();
        }
    }

    private static void Sheet(IExcelDataReader reader, StringBuilder output, CancellationToken cancellationToken)
    {
        var rows = new List<IReadOnlyList<string>>();
        var more = 0;
        while (reader.Read())
        {
            if (rows.Count >= MaxRowsPerSheet)
            {
                more++;
                continue;
            }

            if (rows.Count % 256 == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            var cells = new string[reader.FieldCount];
            for (var i = 0; i < cells.Length; i++)
            {
                cells[i] = Format(reader.GetValue(i));
            }

            rows.Add(cells);
        }

        // Leading/trailing empty rows and empty columns on the right are just the sheet's unused grid.
        while (rows.Count > 0 && rows[^1].All(string.IsNullOrEmpty))
        {
            rows.RemoveAt(rows.Count - 1);
        }

        while (rows.Count > 0 && rows[0].All(string.IsNullOrEmpty))
        {
            rows.RemoveAt(0);
        }

        var hidden = reader.VisibleState is "hidden" or "veryhidden" ? " (hidden sheet)" : string.Empty;
        output.Append($"\n## {reader.Name}{hidden}\n\n");
        if (rows.Count == 0)
        {
            output.Append("(empty)\n");
            return;
        }

        var width = rows.Max(r => Array.FindLastIndex((string[])r, c => c.Length > 0) + 1);
        output.Append(MarkdownText.Table(rows.Select(r => (IReadOnlyList<string>)r.Take(width).ToList()).ToList()));
        if (more > 0)
        {
            output.Append($"\n[{more} more rows not shown; the sheet has {rows.Count + more} rows]\n");
        }
    }

    internal static string Format(object? value) => value switch
    {
        null => string.Empty,
        DateTime { TimeOfDay.Ticks: 0 } date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime dateTime => dateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        TimeSpan time => time.ToString("c", CultureInfo.InvariantCulture),
        double number => number.ToString("0.###############", CultureInfo.InvariantCulture),
        bool flag => flag ? "TRUE" : "FALSE",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };
}
