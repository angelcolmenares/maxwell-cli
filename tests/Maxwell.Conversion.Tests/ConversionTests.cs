using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using Xunit;

namespace Maxwell.Conversion.Tests;

/// <summary>
/// The built-in converters against real files (Fixtures/Documents, made with python-docx, python-pptx,
/// openpyxl, xlwt and reportlab): each converts to exactly the Markdown in the .md file next to it. After an
/// intended change, regenerate with <c>MAXWELL_UPDATE_GOLDEN=1 dotnet test --filter ConversionGoldenTests</c>
/// and review the diff.
/// </summary>
public sealed class ConversionGoldenTests
{
    [Theory]
    [InlineData("report.docx")]
    [InlineData("deck.pptx")]
    [InlineData("sales.xlsx")]
    [InlineData("prices.xlsx")] // like a workbook saved by Excel: shared formulas, cached values, a 731-row sheet
    [InlineData("legacy.xls")]
    [InlineData("report.pdf")]  // headings by font size, a list, a table, two pages (make_pdfs.py)
    [InlineData("columns.pdf")] // two columns in reading order, a word hyphenated across lines
    [InlineData("page.html")]
    [InlineData("analysis.ipynb")]
    [InlineData("book.epub")]
    public async Task Converts(string fixture)
    {
        var path = Path.Combine(FixturesDirectory(), fixture);
        var markdown = await DocumentConverters.Default.ConvertFileAsync(path);

        var expectedFile = path + ".md";
        if (Environment.GetEnvironmentVariable("MAXWELL_UPDATE_GOLDEN") == "1")
        {
            await File.WriteAllTextAsync(expectedFile, markdown);
        }

        Assert.Equal((await File.ReadAllTextAsync(expectedFile)).ReplaceLineEndings("\n"), markdown);
    }

    internal static string FixturesDirectory([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "Fixtures", "Documents");
}

/// <summary>Edge cases, on small Office packages written by hand.</summary>
public sealed class ConverterTests
{
    private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private static string Convert(string fileName, byte[] bytes)
    {
        DocumentConverters.Default.TryGet(Path.GetExtension(fileName), out var converter);
        using var stream = new MemoryStream(bytes);
        return DocumentConverters.Run(converter, stream, new ConversionContext { FileName = fileName, Converters = DocumentConverters.Default });
    }

    private static byte[] Zip(params (string Path, string Content)[] parts)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in parts)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(content);
            }
        }

        return buffer.ToArray();
    }

    private static byte[] Docx(string body, params (string Path, string Content)[] more) =>
        Zip([("word/document.xml", $"""<w:document xmlns:w="{WordNs}" xmlns:r="{RelNs}"><w:body>{body}</w:body></w:document>"""), .. more]);

    private static string P(string text, string? style = null, string properties = "") =>
        $"<w:p><w:pPr>{(style is null ? "" : $"<w:pStyle w:val=\"{style}\"/>")}{properties}</w:pPr><w:r><w:t xml:space=\"preserve\">{text}</w:t></w:r></w:p>";

    [Fact]
    public void Docx_HeadingsFromStyleIdsNamesAndOutlineLevels()
    {
        var styles = $"""
            <w:styles xmlns:w="{WordNs}">
              <w:style w:type="paragraph" w:styleId="Titre2"><w:name w:val="heading 2"/></w:style>
              <w:style w:type="paragraph" w:styleId="Custom"><w:name w:val="My Section"/><w:basedOn w:val="Titre2"/></w:style>
            </w:styles>
            """;
        var markdown = Convert("a.docx", Docx(
            P("Doc title", "Title") + P("Intro", "Heading1") + P("Localized", "Titre2") + P("Derived", "Custom")
            + P("By outline", properties: "<w:outlineLvl w:val=\"2\"/>") + P("Body text"),
            ("word/styles.xml", styles)));

        Assert.Equal("# Doc title\n\n# Intro\n\n## Localized\n\n## Derived\n\n### By outline\n\nBody text\n", markdown);
    }

    [Fact]
    public void Docx_NestedAndNumberedLists()
    {
        var numbering = $"""
            <w:numbering xmlns:w="{WordNs}">
              <w:abstractNum w:abstractNumId="0"><w:lvl w:ilvl="0"><w:numFmt w:val="bullet"/></w:lvl><w:lvl w:ilvl="1"><w:numFmt w:val="bullet"/></w:lvl></w:abstractNum>
              <w:abstractNum w:abstractNumId="1"><w:lvl w:ilvl="0"><w:numFmt w:val="decimal"/></w:lvl><w:lvl w:ilvl="1"><w:numFmt w:val="lowerLetter"/></w:lvl></w:abstractNum>
              <w:num w:numId="1"><w:abstractNumId w:val="0"/></w:num>
              <w:num w:numId="2"><w:abstractNumId w:val="1"/></w:num>
            </w:numbering>
            """;
        static string Item(string text, int numId, int level) =>
            P(text, properties: $"<w:numPr><w:ilvl w:val=\"{level}\"/><w:numId w:val=\"{numId}\"/></w:numPr>");

        var markdown = Convert("a.docx", Docx(
            Item("apples", 1, 0) + Item("green", 1, 1) + Item("pears", 1, 0)
            + Item("first", 2, 0) + Item("detail a", 2, 1) + Item("detail b", 2, 1) + Item("second", 2, 0) + Item("detail again", 2, 1),
            ("word/numbering.xml", numbering)));

        Assert.Equal(
            "- apples\n   - green\n- pears\n\n1. first\n   1. detail a\n   2. detail b\n2. second\n   1. detail again\n",
            markdown);
    }

    [Fact]
    public void Docx_EmphasisLinksFootnotesAndDeletedText()
    {
        var body = $"""
            <w:p>
              <w:r><w:t xml:space="preserve">Read </w:t></w:r>
              <w:r><w:rPr><w:b/></w:rPr><w:t xml:space="preserve">the </w:t></w:r>
              <w:r><w:rPr><w:b/></w:rPr><w:t>docs</w:t></w:r>
              <w:r><w:rPr><w:b w:val="0"/><w:i/></w:rPr><w:t xml:space="preserve"> now</w:t></w:r>
              <w:r><w:t xml:space="preserve"> at </w:t></w:r>
              <w:hyperlink r:id="rId9"><w:r><w:t>the site</w:t></w:r></w:hyperlink>
              <w:del><w:r><w:delText>removed</w:delText></w:r></w:del>
              <w:r><w:t>.</w:t></w:r>
              <w:r><w:footnoteReference w:id="7"/></w:r>
            </w:p>
            """;
        var rels = """
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rId9" Type="hyperlink" Target="https://example.com/docs" TargetMode="External"/>
            </Relationships>
            """;
        var footnotes = $"""<w:footnotes xmlns:w="{WordNs}"><w:footnote w:id="7"><w:p><w:r><w:t>A note.</w:t></w:r></w:p></w:footnote></w:footnotes>""";

        var markdown = Convert("a.docx", Docx(body, ("word/_rels/document.xml.rels", rels), ("word/footnotes.xml", footnotes)));

        Assert.Equal("Read **the docs** *now* at [the site](https://example.com/docs).[^1]\n\n[^1]: A note.\n", markdown);
    }

    [Fact]
    public void Docx_TablesKeepTheirGridWithMergedCells()
    {
        var table = """
            <w:tbl>
              <w:tr><w:tc><w:p><w:r><w:t>Name</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>Q1</w:t></w:r></w:p></w:tc><w:tc><w:p><w:r><w:t>Q2</w:t></w:r></w:p></w:tc></w:tr>
              <w:tr><w:tc><w:p><w:r><w:t>Both</w:t></w:r></w:p></w:tc><w:tc><w:tcPr><w:gridSpan w:val="2"/></w:tcPr><w:p><w:r><w:t>a|b</w:t></w:r></w:p><w:p><w:r><w:t>second line</w:t></w:r></w:p></w:tc></w:tr>
            </w:tbl>
            """;

        Assert.Equal(
            "| Name | Q1 | Q2 |\n| --- | --- | --- |\n| Both | a\\|b<br>second line |  |\n",
            Convert("a.docx", Docx(table)));
    }

    [Fact]
    public void Docx_NotAZip_SaysSo()
    {
        var error = Assert.Throws<DocumentConversionException>(() => Convert("broken.docx", Encoding.UTF8.GetBytes("not a document")));
        Assert.Contains("broken.docx", error.Message, StringComparison.Ordinal);
        Assert.Contains("not a zip", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Docx_DoesNotResolveExternalEntities()
    {
        var document = $"""<?xml version="1.0"?><!DOCTYPE w:document [<!ENTITY x SYSTEM "file:///etc/passwd">]><w:document xmlns:w="{WordNs}"><w:body><w:p><w:r><w:t>&x;</w:t></w:r></w:p></w:body></w:document>""";
        Assert.Throws<DocumentConversionException>(() => Convert("evil.docx", Zip(("word/document.xml", document))));
    }

    [Fact]
    public void Pptx_SlidesInPresentationOrderWithNotes()
    {
        const string p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        const string a = "http://schemas.openxmlformats.org/drawingml/2006/main";
        static string Slide(string title, string body) => $"""
            <p:sld xmlns:p="{p}" xmlns:a="{a}"><p:cSld><p:spTree>
              <p:sp><p:nvSpPr><p:nvPr><p:ph type="title"/></p:nvPr></p:nvSpPr><p:txBody><a:p><a:r><a:t>{title}</a:t></a:r></a:p></p:txBody></p:sp>
              <p:sp><p:nvSpPr><p:nvPr><p:ph idx="1"/></p:nvPr></p:nvSpPr><p:txBody><a:p><a:r><a:t>{body}</a:t></a:r></a:p><a:p><a:pPr lvl="1"/><a:r><a:t>sub point</a:t></a:r></a:p></p:txBody></p:sp>
            </p:spTree></p:cSld></p:sld>
            """;
        var presentation = $"""<p:presentation xmlns:p="{p}" xmlns:r="{RelNs}"><p:sldIdLst><p:sldId id="256" r:id="rB"/><p:sldId id="257" r:id="rA"/></p:sldIdLst></p:presentation>""";
        var rels = """
            <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
              <Relationship Id="rA" Type="slide" Target="slides/slide1.xml"/>
              <Relationship Id="rB" Type="slide" Target="slides/slide2.xml"/>
            </Relationships>
            """;
        var slide2Rels = """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="n" Type="notesSlide" Target="../notesSlides/notesSlide1.xml"/></Relationships>""";
        var notes = $"""<p:notes xmlns:p="{p}" xmlns:a="{a}"><p:cSld><p:spTree><p:sp><p:nvSpPr><p:nvPr><p:ph type="body"/></p:nvPr></p:nvSpPr><p:txBody><a:p><a:r><a:t>Say hello.</a:t></a:r></a:p></p:txBody></p:sp></p:spTree></p:cSld></p:notes>""";

        var markdown = Convert("deck.pptx", Zip(
            ("ppt/presentation.xml", presentation),
            ("ppt/_rels/presentation.xml.rels", rels),
            ("ppt/slides/slide1.xml", Slide("Second", "later")),
            ("ppt/slides/slide2.xml", Slide("First", "opening")),
            ("ppt/slides/_rels/slide2.xml.rels", slide2Rels),
            ("ppt/notesSlides/notesSlide1.xml", notes)));

        Assert.Equal(
            "<!-- Slide number: 1 -->\n# First\n\nopening\n- sub point\n\n### Notes:\nSay hello.\n\n<!-- Slide number: 2 -->\n# Second\n\nlater\n- sub point\n",
            markdown);
    }

    [Fact]
    public void Html_DropsScriptsStylesAndBase64Images()
    {
        var html = "<html><head><style>p{color:red}</style><script>alert(1)</script></head><body><p>Hi <img src=\"data:image/png;base64,iVBORw0KGgo=\" alt=\"dot\"> there</p></body></html>";
        var markdown = Convert("p.html", Encoding.UTF8.GetBytes(html));

        Assert.DoesNotContain("alert", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("color", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("base64", markdown, StringComparison.Ordinal);
        Assert.Contains("Hi", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Notebook_LongOutputsAreShortened()
    {
        var output = new string('x', NotebookConverter.MaxOutputChars + 500);
        var notebook = "{\"cells\":[{\"cell_type\":\"code\",\"source\":\"print('x' * 2500)\",\"outputs\":[{\"output_type\":\"stream\",\"text\":\"" + output + "\"}]}],\"metadata\":{\"kernelspec\":{\"language\":\"python\"}}}";

        var markdown = Convert("n.ipynb", Encoding.UTF8.GetBytes(notebook));

        Assert.Contains("```python\nprint('x' * 2500)\n```", markdown, StringComparison.Ordinal);
        Assert.Contains("[500 more characters of output]", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Zip_ConvertsWhatItCanAndNotesTheRest()
    {
        var fixtures = ConversionGoldenTests.FixturesDirectory();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntryFromFile(Path.Combine(fixtures, "sales.xlsx"), "data/sales.xlsx");
            using (var writer = new StreamWriter(zip.CreateEntry("notes.txt").Open()))
            {
                writer.Write("plain notes");
            }

            zip.CreateEntry("assets/").Open().Dispose();
            using (var binary = zip.CreateEntry("blob.bin").Open())
            {
                binary.Write([0, 1, 2, 3, 0, 255]);
            }

            using (var broken = new StreamWriter(zip.CreateEntry("bad.docx").Open()))
            {
                broken.Write("not really a docx");
            }
        }

        var markdown = Convert("bundle.zip", buffer.ToArray());

        Assert.StartsWith("Archive bundle.zip: 4 files", markdown, StringComparison.Ordinal);
        Assert.Contains("## File: data/sales.xlsx\n\n## Sales", markdown, StringComparison.Ordinal);
        Assert.Contains("## File: notes.txt\n\nplain notes", markdown, StringComparison.Ordinal);
        Assert.Contains("## File: blob.bin\n\n(binary file, 6 B, not converted)", markdown, StringComparison.Ordinal);
        Assert.Contains("## File: bad.docx\n\n(could not be converted:", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Zip_RefusesEntriesThatExpandTooFar()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var bomb = zip.CreateEntry("zeros.txt", CompressionLevel.SmallestSize).Open();
            var zeros = new byte[1024 * 1024];
            for (var i = 0; i < 21; i++)
            {
                bomb.Write(zeros);
            }
        }

        var markdown = Convert("bomb.zip", buffer.ToArray());

        Assert.Contains("## File: zeros.txt\n\n(21 MB, too big to include)", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Spreadsheet_FormatsValuesPlainly()
    {
        Assert.Equal("2026-11-30", SpreadsheetConverter.Format(new DateTime(2026, 11, 30)));
        Assert.Equal("2026-11-30 14:05:00", SpreadsheetConverter.Format(new DateTime(2026, 11, 30, 14, 5, 0)));
        Assert.Equal("3", SpreadsheetConverter.Format(3.0));
        Assert.Equal("0.1", SpreadsheetConverter.Format(0.1));
        Assert.Equal("1234567.891", SpreadsheetConverter.Format(1234567.891));
        Assert.Equal("TRUE", SpreadsheetConverter.Format(true));
        Assert.Equal(string.Empty, SpreadsheetConverter.Format(null));
    }

    [Fact]
    public void MarkdownTable_PadsRaggedRowsAndEscapesPipes()
    {
        Assert.Equal(
            "| a | b |\n| --- | --- |\n| 1 |  |\n| x\\|y | 2 |\n",
            MarkdownText.Table([["a", "b"], ["1"], ["x|y", "2"]]));
    }
}

/// <summary>Spreadsheets: long sheets sampled in attachments, complete for read; formulas summarized.</summary>
public sealed class SpreadsheetTests
{
    private static readonly string Prices = Path.Combine(ConversionGoldenTests.FixturesDirectory(), "prices.xlsx");

    [Fact]
    public async Task AnAttachmentSamplesALongSheet_AndSaysHowToGetTheRest()
    {
        var markdown = await DocumentConverters.Default.ConvertFileAsync(Prices);

        Assert.Contains("731 rows × 9 columns (rows 1–731). Showing rows 1–30 and 722–731; use the read tool", markdown, StringComparison.Ordinal);
        Assert.Contains("[rows 31–721 not shown]", markdown, StringComparison.Ordinal);
        Assert.InRange(markdown.Length, 1000, 8000);
    }

    [Fact]
    public async Task ReadGetsEveryRow()
    {
        var markdown = await DocumentConverters.Default.ConvertFileAsync(Prices, complete: true);

        Assert.DoesNotContain("not shown", markdown, StringComparison.Ordinal);
        var sheet2 = markdown[markdown.IndexOf("## Sheet2", StringComparison.Ordinal)..];
        Assert.Equal(731 + 1, sheet2.Split('\n').Count(line => line.StartsWith("| ", StringComparison.Ordinal))); // 731 rows + the "| --- |" line
    }

    [Fact]
    public async Task FormulasAreSummarizedPerSheet()
    {
        var markdown = await DocumentConverters.Default.ConvertFileAsync(Prices);

        Assert.Contains("- `E2:E4  =C2+D2`", markdown, StringComparison.Ordinal);
        Assert.Contains("- `C5:E5  =SUM(C2:C4)`", markdown, StringComparison.Ordinal); // filled across
        Assert.Contains("- `B2:B731  =$B$1*A2/100/365`", markdown, StringComparison.Ordinal); // a shared formula
        Assert.Contains("- `A3:A731  =C2`", markdown, StringComparison.Ordinal);
        Assert.Contains("- `I2  =G731`", markdown, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("A2+B2", 1, 0, "A3+B3")]
    [InlineData("$B$1*A2/100/365", 5, 0, "$B$1*A7/100/365")]
    [InlineData("SUM(C2:C4)", 0, 2, "SUM(E2:E4)")]
    [InlineData("A$1+$A1", 2, 2, "C$1+$A3")]
    [InlineData("\"A1 stays\"&A1", 1, 0, "\"A1 stays\"&A2")]
    [InlineData("LOG10(A1)+Sheet2!B2", 1, 1, "LOG10(B2)+Sheet2!C3")]
    public void SharedFormulasShift(string formula, int rows, int columns, string expected) =>
        Assert.Equal(expected, SpreadsheetFormulas.Shift(formula, rows, columns));

    [Fact]
    public void SharedFormulasAcrossABlock_AreExpandedPerCell()
    {
        const string xml = """
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>
              <row r="2"><c r="B2"><f t="shared" ref="B2:C3" si="0">A2*2</f><v>2</v></c><c r="C2"><f t="shared" si="0"/><v>4</v></c></row>
              <row r="3"><c r="B3"><f t="shared" si="0"/><v>6</v></c><c r="C3"><f t="shared" si="0"/><v>12</v></c></row>
              <row r="5"><c r="D5"><f>NOW()</f></c></row>
            </sheetData></worksheet>
            """;
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        var cells = SpreadsheetFormulas.ReadCells(stream, default);

        Assert.Contains((3, 3, "B3*2"), cells);
        Assert.Equal(["B2:C3  =A2*2", "D5  =NOW()"], SpreadsheetFormulas.Summarize(cells));
    }

    [Fact]
    public void ColumnNames()
    {
        Assert.Equal("A", SpreadsheetFormulas.ColumnName(1));
        Assert.Equal("Z", SpreadsheetFormulas.ColumnName(26));
        Assert.Equal("AA", SpreadsheetFormulas.ColumnName(27));
        Assert.Equal("XFD", SpreadsheetFormulas.ColumnName(16384));
        Assert.Equal(16384, SpreadsheetFormulas.ColumnIndex("XFD"));
    }
}

/// <summary>PDF specifics.</summary>
public sealed class PdfTests
{
    [Fact]
    public async Task AScannedPdf_FailsWithAReason_SoAnOcrToolCanBeTried()
    {
        var error = await Assert.ThrowsAsync<DocumentConversionException>(() =>
            DocumentConverters.Default.ConvertFileAsync(Path.Combine(ConversionGoldenTests.FixturesDirectory(), "scanned.pdf")));
        Assert.Equal("scanned.pdf has no text layer (1 page of images, probably scanned); reading it needs OCR", error.Message);
    }

    [Fact]
    public void NotAPdf_SaysSo()
    {
        DocumentConverters.Default.TryGet(".pdf", out var converter);
        using var stream = new MemoryStream("%PDF-1.4 and nothing else"u8.ToArray());
        var error = Assert.Throws<DocumentConversionException>(() =>
            DocumentConverters.Run(converter, stream, new ConversionContext { FileName = "x.pdf", Converters = DocumentConverters.Default }));
        Assert.StartsWith("x.pdf isn't a PDF Maxwell can read", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void HyphenatedWordsAreJoined()
    {
        List<string> lines = ["it is more difficult to com-", "pile than typed ones", "a well-known word-", "Capitalized stays", "end-", "of"];
        PdfConverter.JoinHyphenated(lines);
        Assert.Equal(["it is more difficult to compile", "than typed ones", "a well-known word-", "Capitalized stays", "endof"], lines);
    }

    [Fact]
    public void LigaturesAndControlCharactersAreCleaned() =>
        Assert.Equal("efficient flow final", PdfConverter.Clean("e\uFB03cient \uFB02ow\u0007 \uFB01nal"));

    [Theory]
    [InlineData("Dynamic languages such as JavaScript are more difficult to compile than statically typed ones.", true)]
    [InlineData("Region  Q1   Q2\nNorth 1200 1350\nSouth  980 1010\nEast  1100 1210\nWest   870  905", true)]
    [InlineData("%(-.48&79)&$ !  (-.45)1  %'%$ & 2 * 3 3& % % 3 % &%% *% %%:-:7:;$ 7& '(-.45) % &$ ($", false)]
    [InlineData("Page 3", true)] // too short to judge
    public void TellsTextFromUndecodableGlyphs(string text, bool readable) =>
        Assert.Equal(readable, PdfConverter.IsReadable(text));

    [Theory]
    [InlineData("Informe Trimestral", "Informe Trimestral")]
    [InlineData("untitled", "")]
    [InlineData("Microsoft Word - informe final.docx", "")]
    [InlineData("scan_0001.pdf", "")]
    public void PlaceholderTitlesAreIgnored(string title, string expected) =>
        Assert.Equal(expected, PdfConverter.UsefulTitle(title));

    [Theory]
    [InlineData("Trace-based Just-in-Time Type Specialization for Dynamic", "Languages", true)] // long: wrapped
    [InlineData("Origins,", "Developments", true)]
    [InlineData("Analysis of the", "results", true)]
    [InlineData("Informe Trimestral", "Resumen", false)] // two headings
    public void WrappedHeadingsAreOneHeading(string heading, string next, bool continues) =>
        Assert.Equal(continues, PdfConverter.Continues(heading, next));
}

/// <summary>The conversion cache.</summary>
public sealed class ConversionCacheTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maxwell-cache-").FullName;

    private string File(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task ConvertsOnce_PerContentAndConverter()
    {
        var cache = new ConversionCache(Path.Combine(_dir, "cache"));
        var path = File("a.txt", "one");
        var calls = 0;
        Task<string> Convert() => Task.FromResult($"converted {++calls}");

        Assert.Equal("converted 1", await cache.GetOrAddAsync(path, "x", Convert));
        Assert.Equal("converted 1", await cache.GetOrAddAsync(path, "x", Convert));       // cached
        Assert.Equal("converted 2", await cache.GetOrAddAsync(path, "y", Convert));       // another converter
        Assert.Equal("converted 1", await cache.GetOrAddAsync(File("copy.txt", "one"), "x", Convert)); // same content elsewhere

        System.IO.File.WriteAllText(path, "two");                                         // the file changed
        Assert.Equal("converted 3", await cache.GetOrAddAsync(path, "x", Convert));
    }

    [Fact]
    public async Task FailuresAreNotKept()
    {
        var cache = new ConversionCache(Path.Combine(_dir, "cache"));
        var path = File("a.txt", "one");

        await Assert.ThrowsAsync<DocumentConversionException>(() =>
            cache.GetOrAddAsync(path, "x", () => throw new DocumentConversionException("broken")));

        Assert.Null(await cache.TryGetAsync(path, "x"));
        Assert.Equal("ok", await cache.GetOrAddAsync(path, "x", () => Task.FromResult("ok")));
    }

    [Fact]
    public async Task TheLeastRecentlyUsedGoWhenItIsFull()
    {
        var cache = new ConversionCache(Path.Combine(_dir, "cache"), maxBytes: 2500);
        var paths = Enumerable.Range(1, 3).Select(i => File($"{i}.txt", $"file {i}")).ToList();

        await cache.SetAsync(paths[0], "x", new string('a', 1000));
        await cache.SetAsync(paths[1], "x", new string('b', 1000));
        foreach (var entry in Directory.EnumerateFiles(Path.Combine(_dir, "cache"), "*.md", SearchOption.AllDirectories))
        {
            System.IO.File.SetLastWriteTimeUtc(entry, DateTime.UtcNow.AddMinutes(-10));
        }

        Assert.NotNull(await cache.TryGetAsync(paths[0], "x"));       // used again: now the most recent
        await cache.SetAsync(paths[2], "x", new string('c', 1000));   // 3000 bytes > 2500: prune to ≤ 2000

        Assert.NotNull(await cache.TryGetAsync(paths[0], "x"));
        Assert.Null(await cache.TryGetAsync(paths[1], "x"));
        Assert.NotNull(await cache.TryGetAsync(paths[2], "x"));
    }

    [Fact]
    public async Task ConvertersWithACache_ConvertEachFileOnce_PerMode()
    {
        var counting = new CountingConverter();
        var converters = new DocumentConverters([counting]).WithCache(new ConversionCache(Path.Combine(_dir, "cache")));
        var path = File("doc.count", "content");

        await converters.ConvertFileAsync(path);
        await converters.ConvertFileAsync(path);
        Assert.Equal(1, counting.Calls);

        await converters.ConvertFileAsync(path, complete: true); // read's complete conversion is kept apart
        Assert.Equal(2, counting.Calls);
    }

    private sealed class CountingConverter : IDocumentConverter
    {
        public int Calls;
        public IReadOnlyCollection<string> Extensions { get; } = [".count"];

        public string Convert(Stream input, ConversionContext context)
        {
            Interlocked.Increment(ref Calls);
            return $"# {context.FileName} ({(context.Complete ? "complete" : "sampled")})";
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
