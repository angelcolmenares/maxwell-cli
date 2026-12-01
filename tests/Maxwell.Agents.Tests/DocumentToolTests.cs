using System.Runtime.CompilerServices;
using System.Text;
using Maxwell.Agents.Attachments;
using Maxwell.Conversion;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>The sample documents, kept with the conversion tests.</summary>
internal static class DocumentFixtures
{
    public static string Directory([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "Maxwell.Conversion.Tests", "Fixtures", "Documents"));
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
        File.Copy(Path.Combine(DocumentFixtures.Directory(), "report.docx"), Path.Combine(_dir, "report.docx"));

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

/// <summary>The read tool on documents, binaries and text.</summary>
public sealed class ReadToolDocumentTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("maxwell-read-").FullName;

    [Fact]
    public async Task ADocumentIsReadAsItsMarkdown_AndCanBePaged()
    {
        File.Copy(Path.Combine(DocumentFixtures.Directory(), "prices.xlsx"), Path.Combine(_dir, "prices.xlsx"));
        var read = new Maxwell.Agents.Tools.ReadFileTool(_dir);

        var all = await read.Read("prices.xlsx");
        Assert.StartsWith("prices.xlsx (XLSX converted to Markdown, ", all, StringComparison.Ordinal);
        Assert.Contains("| 1275 |", all, StringComparison.Ordinal);

        var page = await read.Read("prices.xlsx", startLine: 1, endLine: 3);
        Assert.Equal(4, page.TrimEnd().Split('\n').Length); // the header line + 3
        Assert.Contains("1\t## Sheet1", page, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BinaryFilesGetAnError_NotGarbage()
    {
        await File.WriteAllBytesAsync(Path.Combine(_dir, "blob.bin"), [0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 13]);

        var result = await new Maxwell.Agents.Tools.ReadFileTool(_dir).Read("blob.bin");

        Assert.StartsWith("Error: blob.bin is a binary file (8 bytes)", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Utf16TextIsStillText()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "notes.txt"), "hola\nmundo\n", Encoding.Unicode);

        var result = await new Maxwell.Agents.Tools.ReadFileTool(_dir).Read("notes.txt");

        Assert.Contains("1\thola", result, StringComparison.Ordinal);
        Assert.Contains("2\tmundo", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADamagedDocumentSaysWhy()
    {
        await File.WriteAllTextAsync(Path.Combine(_dir, "broken.docx"), "nope");

        var result = await new Maxwell.Agents.Tools.ReadFileTool(_dir).Read("broken.docx");

        Assert.StartsWith("Error: broken.docx isn't a valid Office file", result, StringComparison.Ordinal);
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
