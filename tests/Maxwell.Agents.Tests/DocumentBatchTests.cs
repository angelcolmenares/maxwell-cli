using System.Runtime.CompilerServices;
using Maxwell.Agents.Attachments;
using Maxwell.Agents.Batches;
using Maxwell.Agents.Documents;
using Maxwell.Conversion;

namespace Maxwell.Agents.Tests;

/// <summary><c>maxwell-cli convert</c>, <c>/convert</c> and convert-docs.sh: documents to .md files, in full, only what changed.</summary>
public sealed class DocumentBatchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-convert-").FullName;

    private string Docs => Path.Combine(_root, "docs");

    private static string Fixtures([CallerFilePath] string source = "") =>
        Path.Combine(Path.GetDirectoryName(source)!, "..", "Maxwell.Conversion.Tests", "Fixtures", "Documents");

    /// <summary>docs/: a PDF, a sheet of 731 rows, a deck, a Word file, a protected PDF, notes; docs/sub/: an EPUB.</summary>
    private void MakeDocs()
    {
        Directory.CreateDirectory(Path.Combine(Docs, "sub"));
        foreach (var name in new[] { "report.pdf", "prices.xlsx", "deck.pptx", "report.docx", "report-locked.pdf" })
        {
            File.Copy(Path.Combine(Fixtures(), name), Path.Combine(Docs, name));
        }

        File.Copy(Path.Combine(Fixtures(), "book.epub"), Path.Combine(Docs, "sub", "book.epub"));
        File.WriteAllText(Path.Combine(Docs, "notas.txt"), "plain text: not converted");
    }

    /// <summary>Answers the password prompt, as the chat would.</summary>
    private sealed class Typist(string password) : IPasswordPrompt
    {
        public Task<string?> AskAsync(PasswordRequest request, CancellationToken cancellationToken) => Task.FromResult<string?>(password);
    }

    private async Task<(DocumentBatchResult Result, List<DocumentBatchItem> Items)> Run(DocumentBatchRequest request, IPasswordPrompt? prompt = null)
    {
        var items = new List<DocumentBatchItem>();
        var result = await DocumentBatch.RunAsync(request with { WorkingDirectory = _root }, DocumentConverters.Default, prompt, items.Add);
        return (result, items);
    }

    private static DocumentBatchRequest Of(params string[] sources) => new() { Sources = sources };

    private string Text(string relative) => File.ReadAllText(Path.Combine(_root, relative));

    [Fact]
    public async Task A_folder_goes_to_folder_md_in_full()
    {
        MakeDocs();
        var before = Directory.GetFiles(Docs, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

        var (result, items) = await Run(Of("docs"));

        Assert.Equal((4, 0, 0, 1, 1), (result.Converted, result.UpToDate, result.Skipped, result.Failed, result.Ignored));
        Assert.Equal(["deck.pptx.md", "prices.xlsx.md", "report.docx.md", "report.pdf.md"],
            Directory.GetFiles(Path.Combine(_root, "docs-md")).Select(Path.GetFileName).Order());
        Assert.Equal(File.ReadAllText(Path.Combine(Fixtures(), "report.pdf.md")).ReplaceLineEndings("\n"), Text("docs-md/report.pdf.md"));

        // Every row of the sheet - an attachment shows only its first and last ones.
        Assert.True(Text("docs-md/prices.xlsx.md").Split('\n').Count(l => l.StartsWith("| ")) > 700);

        Assert.Contains(items, i => i.Source.EndsWith("deck.pptx") && i.Detail.Contains("slides,"));
        Assert.Contains(items, i => i.Source.EndsWith("report.pdf") && i.Detail.Contains("2 pages"));
        Assert.Contains(items, i => i.Status == DocumentBatchStatus.Failed && i.Detail.Contains("password-protected"));
        Assert.All(before, file => Assert.Equal(file.Value, File.ReadAllBytes(file.Key))); // documents untouched
    }

    [Fact]
    public async Task Only_what_changed_is_converted_again()
    {
        MakeDocs();
        await Run(Of("docs"));

        var (again, _) = await Run(Of("docs"));
        Assert.Equal((0, 4), (again.Converted, again.UpToDate));

        File.SetLastWriteTimeUtc(Path.Combine(Docs, "report.pdf"), DateTime.UtcNow.AddMinutes(1));
        var (changed, items) = await Run(Of("docs"));
        Assert.Equal((1, 3), (changed.Converted, changed.UpToDate));
        Assert.Contains(items, i => i.Source.EndsWith("report.pdf") && i.Status == DocumentBatchStatus.Converted);

        var (forced, _) = await Run(Of("docs") with { Overwrite = true });
        Assert.Equal(4, forced.Converted);
    }

    [Fact]
    public async Task Files_alone_go_next_to_themselves_and_recursive_keeps_subfolders()
    {
        MakeDocs();
        var (single, _) = await Run(Of("docs/report.docx", "docs/deck.pptx"));
        Assert.Equal(("next to each document", 2), (single.Output, single.Converted));
        Assert.True(File.Exists(Path.Combine(Docs, "report.docx.md")));

        var (tree, _) = await Run(Of("docs") with { Recursive = true, OutputDirectory = "kb" }, new Typist("s3cret"));
        Assert.True(File.Exists(Path.Combine(_root, "kb", "sub", "book.epub.md")));
        Assert.False(File.Exists(Path.Combine(_root, "kb", "report.docx.md.md"))); // our own .md files aren't documents

        // The chat asked for the password: converted, and said to be unprotected now.
        Assert.Equal(1, tree.Decrypted);
        Assert.Contains("Informe Trimestral", Text("kb/report-locked.pdf.md"));
        Assert.EndsWith("1 opened with a password - its Markdown isn't protected", tree.Summary());
    }

    [Fact]
    public async Task Two_documents_that_would_become_the_same_file_and_mistakes_in_the_request()
    {
        MakeDocs();
        Directory.CreateDirectory(Path.Combine(_root, "other"));
        File.Copy(Path.Combine(Fixtures(), "report.pdf"), Path.Combine(_root, "other", "report.pdf"));

        var (result, items) = await Run(Of("docs/report.pdf", "other/report.pdf") with { OutputDirectory = "out" });
        Assert.Equal((1, 1), (result.Converted, result.Failed));
        Assert.Contains("also becomes", items[1].Detail);

        var (skipped, notes) = await Run(Of("docs/notas.txt"));
        Assert.Equal(1, skipped.Skipped);
        Assert.StartsWith("skipped: not a document Maxwell converts", notes[0].Detail);

        await Assert.ThrowsAsync<FileBatchException>(() => Run(Of("docs") with { OutputDirectory = "docs" }));
        await Assert.ThrowsAsync<FileBatchException>(() => Run(Of("docs", "other"))); // two folders: say where
        await Assert.ThrowsAsync<FileBatchException>(() => Run(Of("nowhere")));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
