using System.Runtime.CompilerServices;
using Maxwell.Agents.Attachments;
using Maxwell.Conversion;

namespace Maxwell.Agents.Tests;

/// <summary>Protected PDFs attached with @: the chat asks for the password; elsewhere MAXWELL_PDF_PASSWORD.</summary>
public sealed class DocumentPasswordsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-pdf-pw-").FullName;

    /// <summary>A fresh copy of report-locked.pdf (password s3cret), so each test starts with nothing remembered.</summary>
    private string LockedCopy([CallerFilePath] string source = "")
    {
        var fixture = Path.Combine(Path.GetDirectoryName(source)!, "..", "Maxwell.Conversion.Tests", "Fixtures", "Documents", "report-locked.pdf");
        var copy = Path.Combine(_root, Guid.NewGuid().ToString("N")[..8] + "-report.pdf");
        File.Copy(fixture, copy);
        return copy;
    }

    /// <summary>Answers with the given passwords in turn, recording what it was asked.</summary>
    private sealed class Typist(params string?[] answers) : IPasswordPrompt
    {
        private int _next;

        public List<PasswordRequest> Asked { get; } = [];

        public Task<string?> AskAsync(PasswordRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return Task.FromResult(_next < answers.Length ? answers[_next++] : null);
        }
    }

    private static Task<string> Convert(string path, IPasswordPrompt? prompt, string? environment = null) =>
        DocumentPasswords.ConvertAsync(DocumentConverters.Default, path, Path.GetFileName(path), prompt, CancellationToken.None,
            environmentPassword: environment, useEnvironment: false);

    [Fact]
    public async Task The_chat_asks_again_after_a_wrong_password_then_remembers_it()
    {
        var path = LockedCopy();
        var typist = new Typist("nope", "s3cret");

        Assert.Contains("Informe Trimestral", await Convert(path, typist));
        Assert.Equal([new PasswordRequest(Path.GetFileName(path), 1, false), new PasswordRequest(Path.GetFileName(path), 2, true)], typist.Asked);

        // Attached again (or read with the read tool, which never asks): opened without asking.
        var second = new Typist();
        Assert.Contains("Informe Trimestral", await Convert(path, second));
        Assert.Contains("Informe Trimestral", await Convert(path, prompt: null));
        Assert.Empty(second.Asked);
    }

    [Fact]
    public async Task Enter_skips_and_three_wrong_passwords_give_up()
    {
        var skipped = await Assert.ThrowsAsync<DocumentPasswordException>(() => Convert(LockedCopy(), new Typist("")));
        Assert.EndsWith("is password-protected, and no password was given", skipped.Message);

        var typist = new Typist("a", "b", "c", "s3cret");
        var wrong = await Assert.ThrowsAsync<DocumentPasswordException>(() => Convert(LockedCopy(), typist));
        Assert.EndsWith("wrong password, 3 tries", wrong.Message);
        Assert.Equal(3, typist.Asked.Count);
    }

    [Fact]
    public async Task MAXWELL_PDF_PASSWORD_opens_it_where_nothing_can_ask()
    {
        Assert.Contains("Informe Trimestral", await Convert(LockedCopy(), prompt: null, environment: "s3cret"));

        var wrong = await Assert.ThrowsAsync<DocumentPasswordException>(() => Convert(LockedCopy(), prompt: null, environment: "nope"));
        Assert.EndsWith("is password-protected and MAXWELL_PDF_PASSWORD doesn't open it", wrong.Message);

        var none = await Assert.ThrowsAsync<DocumentPasswordException>(() => Convert(LockedCopy(), prompt: null));
        Assert.EndsWith("in the chat (@" + Path.GetFileName(none.Message.Split(' ')[0]) + " or /convert) Maxwell asks for the password; elsewhere set MAXWELL_PDF_PASSWORD", none.Message);
    }

    [Fact]
    public async Task A_wrong_MAXWELL_PDF_PASSWORD_falls_back_to_asking()
    {
        var typist = new Typist("s3cret");
        Assert.Contains("Informe Trimestral", await Convert(LockedCopy(), typist, environment: "nope"));
        Assert.True(Assert.Single(typist.Asked).WrongPassword);
    }

    [Fact]
    public async Task A_changed_file_is_asked_about_again()
    {
        var path = LockedCopy();
        await Convert(path, new Typist("s3cret"));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));

        var typist = new Typist("s3cret");
        await Convert(path, typist);
        Assert.Single(typist.Asked);
    }

    [Fact]
    public async Task The_attachment_says_why_it_was_skipped()
    {
        var path = LockedCopy();
        var reference = new AttachmentReference("@" + Path.GetFileName(path), path, Path.GetFileName(path));

        var opened = await new AttachmentLoader(passwordPrompt: new Typist("s3cret")).LoadAsync(reference);
        Assert.Equal(AttachmentKind.Converted, opened.Kind);
        Assert.Contains("Informe Trimestral", opened.Text);

        var skipped = await new AttachmentLoader(passwordPrompt: new Typist("")).LoadAsync(new AttachmentReference("@x", LockedCopy(), "x.pdf"));
        Assert.Equal(AttachmentKind.Failed, skipped.Kind);
        Assert.EndsWith("no password was given", skipped.Error);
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
