using Maxwell.Agents.Attachments;
using Microsoft.Extensions.AI;

namespace Maxwell.Agents.Tests;

public sealed class AttachmentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "maxwell-attach-" + Guid.NewGuid().ToString("N"));

    public AttachmentTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "docs"));
        File.WriteAllText(Path.Combine(_root, "main.cs"), "class A {}");
        File.WriteAllText(Path.Combine(_root, "docs", "notas año.md"), "# Hola ñandú");
        File.WriteAllBytes(Path.Combine(_root, "pic.png"), new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        File.WriteAllBytes(Path.Combine(_root, "blob.bin"), new byte[] { 1, 2, 0, 3, 4 });
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void Parse_FindsExistingFiles_AndIgnoresMentionsAndEmails()
    {
        var parsed = AttachmentParser.Parse(
            "mira @main.cs, y @pic.png? también (@docs) y @\"docs/notas año.md\" email a@main.cs @Maxwell @nope.pdf @main.cs",
            _root);

        Assert.Equal(
            new[] { "main.cs", "pic.png", "docs", Path.Combine("docs", "notas año.md") },
            parsed.References.Select(r => r.DisplayPath));
        Assert.Equal(new[] { "@nope.pdf" }, parsed.Missing);
    }

    [Fact]
    public void Parse_NoAt_ReturnsNothing() =>
        Assert.Empty(AttachmentParser.Parse("sin adjuntos", _root).References);

    [Fact]
    public void Parse_AcceptsAbsolutePaths() =>
        Assert.Single(AttachmentParser.Parse("@" + Path.Combine(_root, "main.cs"), Path.GetTempPath()).References);

    [Fact]
    public async Task Load_Image_ReturnsBytes()
    {
        var attachment = await LoadAsync("@pic.png");
        Assert.Equal(AttachmentKind.Image, attachment.Kind);
        Assert.Equal("image/png", attachment.MediaType);
        Assert.Equal(8, attachment.Data!.Length);
    }

    [Fact]
    public async Task Load_Image_FailsWhenModelHasNoVision()
    {
        var attachment = await LoadAsync("@pic.png", new AttachmentOptions { SupportsImages = false });
        Assert.Equal(AttachmentKind.Failed, attachment.Kind);
    }

    [Fact]
    public async Task Load_TextFiles_AreInlined()
    {
        Assert.Equal("class A {}", (await LoadAsync("@main.cs")).Text);
        Assert.Contains("ñandú", (await LoadAsync("@\"docs/notas año.md\"")).Text);
    }

    [Fact]
    public async Task Load_Text_IsTruncated()
    {
        File.WriteAllText(Path.Combine(_root, "big.txt"), new string('x', 500));
        var attachment = await LoadAsync("@big.txt", new AttachmentOptions { MaxTextChars = 100 });
        Assert.True(attachment.Truncated);
        Assert.StartsWith(new string('x', 100), attachment.Text);
    }

    [Fact]
    public async Task Load_Directory_ListsEntries()
    {
        var attachment = await LoadAsync("@docs");
        Assert.Equal(AttachmentKind.Directory, attachment.Kind);
        Assert.Contains("notas año.md", attachment.Text);
    }

    [Fact]
    public async Task Load_DamagedPdf_SaysWhy()
    {
        // PDFs are converted built in now; a broken one fails with the reason (no external tool to fall back on here).
        File.WriteAllBytes(Path.Combine(_root, "report.pdf"), "%PDF-1.4"u8.ToArray());
        var attachment = await LoadAsync("@report.pdf", new AttachmentOptions { MarkItDownCommand = "maxwell-no-such-markitdown" });
        Assert.Equal(AttachmentKind.Failed, attachment.Kind);
        Assert.Contains("report.pdf isn't a PDF Maxwell can read", attachment.Error);
    }

    [Fact]
    public void TryDecodeText_RejectsBinary()
    {
        Assert.False(AttachmentLoader.TryDecodeText(new byte[] { 1, 2, 0, 3 }, out _));
        Assert.True(AttachmentLoader.TryDecodeText("hola ñ"u8.ToArray(), out var text));
        Assert.Equal("hola ñ", text);
    }

    [Fact]
    public async Task Build_PutsImageAsDataContent_AndTextInAttachmentBlock()
    {
        var image = await LoadAsync("@pic.png");
        var code = await LoadAsync("@main.cs");

        var message = AttachmentMessageBuilder.Build("describe @pic.png y @main.cs", [image, code]);

        Assert.Equal(ChatRole.User, message.Role);
        Assert.Equal("describe @pic.png y @main.cs", Assert.IsType<TextContent>(message.Contents[0]).Text);
        Assert.Equal("image/png", Assert.IsType<DataContent>(message.Contents[2]).MediaType);
        Assert.Contains("<attachment path=\"main.cs\"", Assert.IsType<TextContent>(message.Contents[3]).Text);
    }

    private async Task<LoadedAttachment> LoadAsync(string token, AttachmentOptions? options = null)
    {
        var reference = Assert.Single(AttachmentParser.Parse(token, _root).References);
        return await new AttachmentLoader(options).LoadAsync(reference);
    }
}
