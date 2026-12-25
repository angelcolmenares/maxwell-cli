using Maxwell.Agents.Attachments;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>@@path: the agent gets the path, not the file - and Tab completes @@, @ and bare paths.</summary>
public sealed class PathReferenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("maxwell-pathrefs-").FullName;
    private string Work => Path.Combine(_root, "work");
    private string Photos => Path.Combine(_root, "photos of may");

    public PathReferenceTests()
    {
        Directory.CreateDirectory(Path.Combine(Work, "images"));
        File.WriteAllText(Path.Combine(Work, "images", "a.png"), "x");
        Directory.CreateDirectory(Photos);
    }

    private static char Sep => Path.DirectorySeparatorChar;

    [Fact]
    public void References_BecomeAbsolutePaths_AndNothingIsRead()
    {
        var (prompt, references) = PathReferences.Expand(
            $"send every image in @@images/ and @@\"{Photos}\" to ignacio@mail.com, then save the log to @@out/sent.log.", Work);

        var images = Path.Combine(Work, "images");
        Assert.Equal($"send every image in {images}{Sep} and \"{Photos}\" to ignacio@mail.com, then save the log to {Path.Combine(Work, "out", "sent.log")}.", prompt);
        Assert.Equal(
            [("@@images/", images, true, true), ($"@@\"{Photos}\"", Photos, true, true), ("@@out/sent.log", Path.Combine(Work, "out", "sent.log"), false, false)],
            references.Select(r => (r.Token, r.FullPath, r.Exists, r.IsDirectory)));
    }

    [Theory]
    [InlineData("no references here")]
    [InlineData("mail me at a@@b.com")]   // @@ must start a word
    [InlineData("write to ignacio@mail.com")]
    public void OtherText_IsLeftAlone(string text)
    {
        var (prompt, references) = PathReferences.Expand(text, Work);
        Assert.Equal(text, prompt);
        Assert.Empty(references);
    }

    [Fact]
    public void AttachmentParsing_IgnoresPathReferences()
    {
        var parsed = AttachmentParser.Parse("look at @@images/a.png and @images/a.png", Work);

        var attached = Assert.Single(parsed.References);
        Assert.Equal("@images/a.png", attached.Token);
        Assert.Empty(parsed.Missing); // "@@images/a.png" isn't a missing attachment
    }

    [Theory]
    [InlineData("send @@ima", "@@images/")]
    [InlineData("send @@images/a", "@@images/a.png ")]
    [InlineData("describe @ima", "@images/")]
    [InlineData("send ./ima", "./images/")]
    public void Tab_CompletesReferencesAttachmentsAndBarePaths(string line, string expected)
    {
        var completion = AttachmentPathCompleter.Complete(line, line.Length, Work)!;
        Assert.Equal(expected, completion.Candidates.Count == 1 ? completion.Render(completion.Candidates[0]) : completion.RenderCommonPrefix());
    }

    [Fact]
    public void Tab_CompletesAbsoluteBarePaths_QuotingSpaces()
    {
        var line = $"zip {_root}{Sep}pho";
        var completion = AttachmentPathCompleter.Complete(line, line.Length, Work)!;
        Assert.Equal($"\"{Photos}{Sep}", completion.Render(completion.Candidates[0]));

        var quoted = $"zip \"{_root}{Sep}photos of";
        Assert.Equal($"\"{Photos}{Sep}", AttachmentPathCompleter.Complete(quoted, quoted.Length, Work)!.Render(AttachmentPathCompleter.Complete(quoted, quoted.Length, Work)!.Candidates[0]));

        var reference = $"zip @@\"{_root}{Sep}photos of";
        Assert.Equal($"@@\"{Photos}{Sep}", AttachmentPathCompleter.Complete(reference, reference.Length, Work)!.Render(AttachmentPathCompleter.Complete(reference, reference.Length, Work)!.Candidates[0]));
    }

    [Theory]
    [InlineData("/home/x", true)]
    [InlineData("~/x", true)]
    [InlineData("./x", true)]
    [InlineData("../x", true)]
    [InlineData("C:\\x", true)]
    [InlineData("c:/x", true)]
    [InlineData("\\\\server\\share", true)]
    [InlineData("images/", false)]      // could be any word: use @@images/ or ./images/
    [InlineData("http://x", false)]
    [InlineData("~", false)]
    public void BarePaths_AreRecognizedOnlyWhenUnmistakable(string word, bool path) =>
        Assert.Equal(path, AttachmentPathCompleter.LooksLikePathStart(word));

    [Fact]
    public void OrdinaryWords_AreNotCompleted()
    {
        Assert.Null(AttachmentPathCompleter.Complete("send ima", 8, Work));
        Assert.Null(AttachmentPathCompleter.Complete("he said \"hi\" ima", 16, Work));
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
