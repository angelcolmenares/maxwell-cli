using Maxwell.App;
using Xunit;

namespace Maxwell.Agents.Tests;

/// <summary>--prompt / --file / --single-turn: what gets sent, and what's a usage error.</summary>
public sealed class ChatStartTests : IDisposable
{
    private readonly string _file = Path.GetTempFileName();

    private static (ChatStart? Start, string? Error) Compose(string? prompt = null, string? file = null, bool singleTurn = false, string? stdin = null) =>
        ChatStart.Compose(
            new MaxwellOptions { Prompt = prompt, PromptFile = file, SingleTurn = singleTurn },
            stdin is null ? null : () => stdin);

    [Fact]
    public void NoOptions_IsAnOrdinaryChat() => Assert.Same(ChatStart.Interactive, Compose().Start);

    [Fact]
    public void APrompt_StartsTheChat_OrIsTheOnlyTurn()
    {
        Assert.Equal(new ChatStart("explain this repo", false), Compose(prompt: "  explain this repo ").Start);
        Assert.Equal(new ChatStart("explain this repo", true), Compose(prompt: "explain this repo", singleTurn: true).Start);
    }

    [Fact]
    public void TheFile_ComesAfterThePrompt_AndPipedInputAfterBoth_ForASingleTurn()
    {
        File.WriteAllText(_file, "\n# The request\nSummarize it.\n");

        Assert.Equal("Review:\n\n# The request\nSummarize it.\n\ndiff --git a b", Compose("Review:", _file, singleTurn: true, stdin: "diff --git a b\n").Start!.Prompt);

        // In a chat, stdin is the keyboard: it isn't read for the prompt.
        Assert.Equal("# The request\nSummarize it.", Compose(file: _file, stdin: "typed later").Start!.Prompt);
    }

    [Fact]
    public void DashMeansStdin_ReadOnce()
    {
        var reads = 0;
        var (start, _) = ChatStart.Compose(new MaxwellOptions { PromptFile = "-", SingleTurn = true }, () => { reads++; return "from a pipe"; });

        Assert.Equal("from a pipe", start!.Prompt);
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData(null, null, true, null, "--single-turn needs a prompt: give --prompt, --file, or pipe it in")]
    [InlineData(null, null, true, "  \n", "--single-turn needs a prompt")]
    [InlineData(null, "-", false, null, "--file - reads the prompt from stdin, but nothing is piped in")]
    [InlineData("   ", null, false, null, "the prompt is empty")]
    [InlineData(null, "/no/such/file.md", false, null, "can't read --file /no/such/file.md")]
    public void UsageErrors(string? prompt, string? file, bool singleTurn, string? stdin, string expected)
    {
        var (start, error) = Compose(prompt, file, singleTurn, stdin);
        Assert.Null(start);
        Assert.StartsWith(expected, error);
    }

    public void Dispose() => File.Delete(_file);
}
