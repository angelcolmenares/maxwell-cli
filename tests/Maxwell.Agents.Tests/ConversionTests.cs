using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using Maxwell.Agents.Attachments;
using Maxwell.Agents.Conversion;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>
/// The built-in converters against real files (Fixtures/Documents, made with python-docx, python-pptx,
/// openpyxl and xlwt): each converts to exactly the Markdown in the .md file next to it. After an
/// intended change, regenerate with <c>MAXWELL_UPDATE_GOLDEN=1 dotnet test --filter ConversionGoldenTests</c>
/// and review the diff.
/// </summary>
public sealed class ConversionGoldenTests
{
    [Theory]
    [InlineData("report.docx")]
    [InlineData("deck.pptx")]
    [InlineData("sales.xlsx")]
    [InlineData("legacy.xls")]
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

/// <summary>How @file attachments use the converters, and fall back to an external markitdown.</summary>
public sealed class AttachmentConversionTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maxwell-conv-").FullName;

    private async Task<LoadedAttachment> Load(string fileName, AttachmentOptions? options = null)
    {
        var path = Path.Combine(_dir, fileName);
        return await new AttachmentLoader(options ?? new AttachmentOptions { MarkItDownCommand = "maxwell-no-such-markitdown" })
            .LoadAsync(new AttachmentReference("@" + fileName, path, fileName));
    }

    [Fact]
    public async Task OfficeFiles_AreConvertedBuiltIn()
    {
        File.Copy(Path.Combine(ConversionGoldenTests.FixturesDirectory(), "report.docx"), Path.Combine(_dir, "report.docx"));

        var attachment = await Load("report.docx");

        Assert.Equal(AttachmentKind.Converted, attachment.Kind);
        Assert.Equal(LoadedAttachment.BuiltInConverter, attachment.Converter);
        Assert.Contains("# Quarterly Report", attachment.Text, StringComparison.Ordinal);
        Assert.Contains("converted=\"maxwell\"", AttachmentMessageBuilder.FormatTextBlock(attachment), StringComparison.Ordinal);
        Assert.Equal("converting", AttachmentLoader.DescribeActivity(attachment.Reference));
    }

    [Fact]
    public async Task ADamagedFile_ReportsWhatWentWrong()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "broken.xlsx"), "not a spreadsheet");

        var attachment = await Load("broken.xlsx");

        Assert.Equal(AttachmentKind.Failed, attachment.Kind);
        Assert.Contains("broken.xlsx", attachment.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FormatsWithoutABuiltInConverter_PointAtBothExternalTools()
    {
        await File.WriteAllBytesAsync(Path.Combine(_dir, "scan.pdf"), [0x25, 0x50, 0x44, 0x46, 0x00, 0x01]);

        var attachment = await Load("scan.pdf");

        Assert.Equal(AttachmentKind.Failed, attachment.Kind);
        Assert.Contains("pip install 'markitdown[all]'", attachment.Error, StringComparison.Ordinal);
        Assert.Contains("ElBruno.MarkItDotNet.Cli", attachment.Error, StringComparison.Ordinal);
        Assert.Contains("maxwell-no-such-markitdown", attachment.Error, StringComparison.Ordinal);
        Assert.Equal("converting with markitdown", AttachmentLoader.DescribeActivity(attachment.Reference));
    }

    [Fact]
    public async Task AnExternalConverter_IsUsedForFormatsWithoutABuiltInOne()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // the fake converter below is a shell script
        }

        var fake = Path.Combine(_dir, "fake-markitdown");
        await File.WriteAllTextAsync(fake, "#!/bin/sh\necho \"# converted $(basename \"$1\")\"\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await File.WriteAllBytesAsync(Path.Combine(_dir, "scan.pdf"), [0x25, 0x50, 0x44, 0x46, 0x00]);

        var attachment = await Load("scan.pdf", new AttachmentOptions { MarkItDownCommand = fake });

        Assert.Equal(AttachmentKind.Converted, attachment.Kind);
        Assert.Equal("fake-markitdown", attachment.Converter);
        Assert.Equal("# converted scan.pdf\n", attachment.Text);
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
